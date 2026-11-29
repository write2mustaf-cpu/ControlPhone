using System.IO;
using System.Windows.Media.Imaging;

namespace ControlPhone.Ai;

/// <summary>
/// Nhìn màn hình điện thoại: chụp ảnh qua ADB, thu nhỏ, nén JPEG rồi gửi cho mô hình có khả năng thị giác.
/// Mọi hàm thuần (kích thước, khả năng của model) đều kiểm thử được; phần nén ảnh chạy trên luồng nền.
/// </summary>
public static class AiVision
{
    /// <summary>Chiều rộng tối đa gửi cho mô hình: đủ đọc chữ trên giao diện, không đốt token vô ích.</summary>
    public const int MaxWidth = 1024;

    /// <summary>Số ảnh tối đa trong một lượt — mỗi ảnh là tiền của người dùng.</summary>
    public const int MaxImagesPerTurn = 3;

    /// <summary>Chất lượng JPEG: 70 vẫn đọc rõ chữ mà nhỏ hơn PNG nhiều lần.</summary>
    public const int JpegQuality = 70;

    /// <summary>Thu nhỏ giữ tỉ lệ, không bao giờ phóng to (phóng to chỉ tốn token mà không thêm thông tin).</summary>
    public static (int W, int H) Fit(int w, int h, int maxWidth = MaxWidth)
    {
        if (w <= 0 || h <= 0) return (0, 0);
        if (maxWidth <= 0 || w <= maxWidth) return (w, h);
        var nw = maxWidth;
        var nh = Math.Max(1, (int)Math.Round(h * (double)maxWidth / w));
        return (nw, nh);
    }

    /// <summary>
    /// Mô hình này có đọc được ảnh không? Đoán theo tên model vì không nhà cung cấp nào báo trước qua API;
    /// đoán sai theo hướng "không" thì công cụ báo lỗi rõ ràng thay vì gửi ảnh vào nơi không nhận.
    /// </summary>
    public static bool Supports(AiProviderKind kind, string model)
    {
        var m = (model ?? "").ToLowerInvariant();
        if (m.Length == 0) return false;
        switch (kind)
        {
            case AiProviderKind.Gemini:
                return m.Contains("gemini");
            case AiProviderKind.Anthropic:
                return m.Contains("claude");
            case AiProviderKind.OpenAi:
                return m.Contains("gpt-4o") || m.Contains("gpt-4.1") || m.Contains("gpt-5")
                    || m.Contains("chatgpt-4o") || m.Contains("o3") || m.Contains("o4");
            default:
                return m.Contains("vision") || m.Contains("-vl") || m.Contains("_vl") || m.Contains("vl-")
                    || m.Contains("llava") || m.Contains("pixtral") || m.Contains("minicpm-v")
                    || m.Contains("gemma3") || m.Contains("gemma-3") || m.Contains("gemini")
                    || m.Contains("gpt-4o") || m.Contains("claude") || m.Contains("qwen2-vl")
                    || m.Contains("qwen2.5-vl") || m.Contains("internvl") || m.Contains("grok-2-vision");
        }
    }

    public static bool Supports(AiProvider p) => Supports(p.Kind, p.Model);

    /// <summary>Nén byte ảnh (PNG từ <c>screencap</c>) thành JPEG và mã hoá base64 để nhét vào yêu cầu.</summary>
    public static AiImage Prepare(byte[] imageBytes, int maxWidth = MaxWidth)
    {
        using var input = new MemoryStream(imageBytes, writable: false);
        var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
        var (w, h) = Fit(frame.PixelWidth, frame.PixelHeight, maxWidth);
        BitmapSource src = frame;
        if (w != frame.PixelWidth || h != frame.PixelHeight)
        {
            var scale = new TransformedBitmap(frame, new System.Windows.Media.ScaleTransform(
                w / (double)frame.PixelWidth, h / (double)frame.PixelHeight));
            src = scale;
        }
        var encoder = new JpegBitmapEncoder { QualityLevel = JpegQuality };
        encoder.Frames.Add(BitmapFrame.Create(src));
        using var output = new MemoryStream();
        encoder.Save(output);
        return new AiImage("image/jpeg", Convert.ToBase64String(output.ToArray()), w, h);
    }

    /// <summary>Chụp màn hình một máy qua ADB và chuẩn bị ảnh. Trả về null nếu máy không trả ảnh hợp lệ.</summary>
    public static async Task<AiImage?> CaptureAsync(string addr, int maxWidth, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(addr)) return null;
        var png = await Adb.AdbClient.ExecOutAsync(addr, "screencap -p", 20000, ct).ConfigureAwait(false);
        // PNG hợp lệ: 8 byte chữ ký \x89PNG\r\n\x1a\n — ảnh rỗng hoặc lỗi shell trả về sẽ không bao giờ lọt qua.
        if (png.Length < 100 || png[0] != 0x89 || png[1] != 0x50 || png[2] != 0x4E || png[3] != 0x47) return null;
        return await Task.Run(() => Prepare(png, maxWidth), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Đổi một điểm trong ảnh (pixel) thành toạ độ chuẩn hoá 0..1 của màn hình máy. Trả về false nếu điểm nằm ngoài ảnh
    /// hoặc kích thước ảnh vô lý — không bao giờ "đoán" một toạ độ để rồi chạm vào chỗ khác.
    /// </summary>
    public static bool TryNormalize(double x, double y, int imgW, int imgH, out double nx, out double ny)
    {
        nx = ny = 0;
        if (imgW <= 0 || imgH <= 0) return false;
        if (double.IsNaN(x) || double.IsNaN(y) || double.IsInfinity(x) || double.IsInfinity(y)) return false;
        if (x < 0 || y < 0 || x > imgW || y > imgH) return false;
        nx = Math.Clamp(x / imgW, 0, 1);
        ny = Math.Clamp(y / imgH, 0, 1);
        return true;
    }

    /// <summary>Mô tả ngắn để hiện trong khung chat và trong sổ kiểm toán.</summary>
    public static string Describe(AiImage img) => $"image {img.Width}×{img.Height} {img.MediaType} ({img.Base64.Length / 1365:N0} KB)";
}

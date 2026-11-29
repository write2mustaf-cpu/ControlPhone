using System.IO;

namespace ControlPhone.Video;

/// <summary>
/// Ghi hình một máy: nhận đúng các gói scrcpy gửi cho bộ giải mã (Annex B + mốc thời gian micro-giây) và biến chúng
/// thành tệp MP4. Chỉ bắt đầu từ khung khoá — tệp mở đầu bằng IDR thì trình phát nào cũng phát được; gói cấu hình
/// (SPS/PPS) đi vào avcC chứ không thành mẫu.
/// </summary>
public sealed class ScreenRecorder : IDisposable
{
    readonly Mp4Writer writer;
    readonly FileStream file;

    /// <summary>Đường dẫn tệp cuối (đuôi .mp4) — tệp tạm .part mới là thứ đang được ghi.</summary>
    public string Path { get; }
    readonly string finalPath, partPath;
    readonly List<byte> scratch = [];
    long samples, skippedNonKey;
    bool disposed;

    ScreenRecorder(string finalPath, FileStream file, Mp4Writer writer)
    {
        Path = finalPath;
        this.finalPath = finalPath;
        partPath = file.Name;
        this.file = file;
        this.writer = writer;
    }

    /// <summary>
    /// Mở tệp và chờ gói cấu hình + khung khoá đầu tiên. Trả null khi chưa biết kích thước hoặc chưa có SPS/PPS —
    /// người gọi gọi lại ở gói kế tiếp.
    /// </summary>
    public static ScreenRecorder? TryStart(string path, byte[] config, int width, int height)
    {
        if (width <= 0 || height <= 0) return null;
        var (sps, pps) = Avcc.ParameterSets(config);
        if (sps == null || pps == null || sps.Length < 4) return null;
        var part = path + ".part";
        var fs = new FileStream(part, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 1 << 16);
        try
        {
            var w = new Mp4Writer(fs, width, height, sps, pps);
            return new ScreenRecorder(path, fs, w);
        }
        catch
        {
            fs.Dispose();
            TryDelete(part);
            return null;
        }
    }

    /// <summary>Số khung đã ghi.</summary>
    public long Frames => samples;

    /// <summary>Số khung bị bỏ vì đến trước khung khoá đầu tiên.</summary>
    public long Skipped => skippedNonKey;

    /// <summary>Thời lượng đã ghi, giây.</summary>
    public double Seconds => writer.Seconds;

    /// <summary>
    /// Đưa một gói vào tệp. <paramref name="ptsUs"/> là mốc thời gian của scrcpy (micro-giây, đã trừ gốc).
    /// Trả về true nếu gói này thành một mẫu.
    /// </summary>
    public bool Push(byte[] packet, bool keyframe, long ptsUs)
    {
        if (disposed) return false;
        if (!keyframe && samples == 0)
        {
            skippedNonKey++;
            return false;   // P-frame trước IDR: không thể giải mã, không đưa vào tệp
        }
        scratch.Clear();
        if (Avcc.Convert(packet, scratch, out var isKey) == 0) return false;
        if (samples == 0 && !isKey) { skippedNonKey++; return false; }

        var ticks = (uint)(Math.Max(0, ptsUs) * Mp4Writer.Timescale / 1_000_000);
        writer.AddSample(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(scratch), ticks, isKey);
        samples++;
        return true;
    }

    /// <summary>Đóng tệp: ghi moov, đổi tên từ .part sang tên cuối. Không ném lỗi.</summary>
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try
        {
            if (writer.SampleCount == 0)
            {
                // chưa có khung nào: tệp MP4 rỗng chỉ là rác, người dùng không nên thấy nó
                file.Dispose();
                TryDelete(partPath);
                return;
            }
            writer.Close();
            file.Dispose();
            if (File.Exists(finalPath)) File.Delete(finalPath);
            File.Move(partPath, finalPath);
        }
        catch
        {
            try { file.Dispose(); } catch { }
            TryDelete(partPath);
        }
    }

    static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}

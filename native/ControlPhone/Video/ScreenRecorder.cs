using System.IO;

namespace ControlPhone.Video;

/// <summary>
/// Ghi hình một máy: nhận đúng các gói scrcpy gửi cho bộ giải mã (Annex B + mốc thời gian micro-giây) và biến chúng
/// thành tệp MP4. Chỉ bắt đầu từ khung khoá — tệp mở đầu bằng IDR thì trình phát nào cũng phát được; gói cấu hình
/// (SPS/PPS) đi vào avcC chứ không thành mẫu.
///
/// Hai tình huống thực tế được xử lý riêng:
/// <list type="bullet">
/// <item>ứng dụng bị đóng đột ngột: moov được ghi lại định kỳ nên phần đã ghi tới điểm lưu cuối vẫn phát được;</item>
/// <item>xoay màn hình giữa lúc ghi: độ phân giải đổi thì bộ mã hoá khởi động lại, nên bản ghi tách sang tệp kế tiếp
/// thay vì nhét khung hình kích thước mới vào một track khai báo kích thước cũ.</item>
/// </list>
/// </summary>
public sealed class ScreenRecorder : IDisposable
{
    /// <summary>Số khung giữa hai điểm lưu (150 khung ≈ 5 giây ở 30 fps).</summary>
    public const int CheckpointFrames = 150;

    readonly string basePath;
    readonly List<string> segments = [];
    Segment? seg;
    byte[] sps = [], pps = [];
    int width, height, sinceCheckpoint, framesInSegment;
    long frames, skippedNonKey;
    bool disposed;

    sealed record Segment(string Path, string PartPath, FileStream File, Mp4Writer Writer);

    ScreenRecorder(string basePath)
    {
        this.basePath = basePath;
        Path = basePath;
    }

    /// <summary>Đường dẫn tệp đầu tiên (đuôi .mp4) — tệp tạm .part mới là thứ đang được ghi.</summary>
    public string Path { get; }

    /// <summary>Các tệp đã hoàn tất, theo thứ tự (nhiều tệp khi độ phân giải đổi giữa lúc ghi).</summary>
    public IReadOnlyList<string> Segments => segments;

    /// <summary>Tổng số khung đã ghi qua mọi tệp.</summary>
    public long Frames => frames;

    /// <summary>Số khung bị bỏ vì đến trước khung khoá đầu tiên.</summary>
    public long Skipped => skippedNonKey;

    /// <summary>Thời lượng đã ghi, giây (tệp đang ghi).</summary>
    public double Seconds => seg?.Writer.Seconds ?? 0;

    /// <summary>
    /// Mở tệp và chờ gói cấu hình + khung khoá đầu tiên. Trả null khi chưa biết kích thước hoặc chưa có SPS/PPS —
    /// người gọi gọi lại ở gói kế tiếp.
    /// </summary>
    public static ScreenRecorder? TryStart(string path, byte[] config, int width, int height)
    {
        if (width <= 0 || height <= 0) return null;
        var (sps, pps) = Avcc.ParameterSets(config);
        if (sps == null || pps == null || sps.Length < 4) return null;
        var rec = new ScreenRecorder(path);
        rec.sps = sps;
        rec.pps = pps;
        rec.width = width;
        rec.height = height;
        if (!rec.OpenSegment(0)) return null;
        return rec;
    }

    /// <summary>
    /// Gói cấu hình mới từ máy. Khi độ phân giải hoặc SPS đổi (xoay màn hình, đổi cấu hình bộ mã hoá) thì tệp hiện tại
    /// được đóng lại và tệp kế tiếp được mở, để mỗi tệp có khai báo kích thước đúng với khung hình bên trong.
    /// Trả về true nếu đã tách sang tệp mới.
    /// </summary>
    public bool PushConfig(byte[] config, int w, int h)
    {
        if (disposed || w <= 0 || h <= 0) return false;
        var (s, p) = Avcc.ParameterSets(config);
        if (s == null || p == null || s.Length < 4) return false;
        if (seg == null)
        {
            sps = s; pps = p; width = w; height = h;
            OpenSegment(0);
            return false;
        }
        if (w == width && h == height && s.AsSpan().SequenceEqual(sps)) return false;
        Finalize(seg);
        sps = s; pps = p; width = w; height = h;
        sinceCheckpoint = 0;
        framesInSegment = 0;
        return OpenSegment(segments.Count);
    }

    /// <summary>
    /// Đưa một gói vào tệp. <paramref name="ptsUs"/> là mốc thời gian của scrcpy (micro-giây). Trả về true nếu gói này
    /// thành một mẫu trong tệp.
    /// </summary>
    public bool Push(byte[] packet, bool keyframe, long ptsUs)
    {
        if (disposed || seg == null) return false;
        if (!keyframe && framesInSegment == 0)
        {
            skippedNonKey++;
            return false;   // P-frame trước IDR: không thể giải mã, không đưa vào tệp
        }
        var scratch = new List<byte>();
        if (Avcc.Convert(packet, scratch, out var isKey) == 0) return false;
        // mỗi tệp (kể cả tệp mở sau khi xoay màn hình) phải bắt đầu bằng IDR: khung P đầu tiên còn tham chiếu
        // hình từ tệp trước nên trình phát không giải mã được
        if (framesInSegment == 0 && !isKey) { skippedNonKey++; return false; }

        var ticks = (uint)(Math.Max(0, ptsUs) * Mp4Writer.Timescale / 1_000_000);
        seg.Writer.AddSample(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(scratch), ticks, isKey);
        frames++;
        framesInSegment++;
        if (++sinceCheckpoint >= CheckpointFrames)
        {
            seg.Writer.Checkpoint();
            sinceCheckpoint = 0;
        }
        return true;
    }

    /// <summary>Ghi moov ngay (điểm lưu) — gọi khi người dùng dừng hoặc theo nhịp của khung.</summary>
    public void Checkpoint()
    {
        if (disposed || seg == null) return;
        seg.Writer.Checkpoint();
        sinceCheckpoint = 0;
    }

    /// <summary>Đóng tệp: ghi moov, đổi tên từ .part sang tên cuối. Không ném lỗi.</summary>
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (seg != null) Finalize(seg);
        seg = null;
    }

    bool OpenSegment(int index)
    {
        var path = index == 0 ? basePath : Suffix(basePath, index + 1);
        var part = path + ".part";
        try
        {
            var fs = new FileStream(part, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 1 << 16);
            try
            {
                seg = new Segment(path, part, fs, new Mp4Writer(fs, width, height, sps, pps));
                return true;
            }
            catch
            {
                fs.Dispose();
                TryDelete(part);
                return false;
            }
        }
        catch
        {
            return false;
        }
    }

    void Finalize(Segment s)
    {
        try
        {
            if (s.Writer.SampleCount == 0)
            {
                // chưa có khung nào: tệp MP4 rỗng chỉ là rác, người dùng không nên thấy nó
                s.File.Dispose();
                TryDelete(s.PartPath);
                return;
            }
            s.Writer.Close();
            s.File.Dispose();
            if (File.Exists(s.Path)) File.Delete(s.Path);
            File.Move(s.PartPath, s.Path);
            segments.Add(s.Path);
        }
        catch
        {
            try { s.File.Dispose(); } catch { }
            TryDelete(s.PartPath);
        }
    }

    /// <summary>"a.mp4" → "a (2).mp4".</summary>
    static string Suffix(string path, int n)
    {
        var dir = System.IO.Path.GetDirectoryName(path) ?? "";
        var name = System.IO.Path.GetFileNameWithoutExtension(path);
        return System.IO.Path.Combine(dir, $"{name} ({n}){System.IO.Path.GetExtension(path)}");
    }

    static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}

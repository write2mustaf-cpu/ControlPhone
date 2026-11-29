using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace ControlPhone.Video;

/// <summary>
/// Ghi MP4 một luồng H.264 (không âm thanh) bằng mã quản lý thuần: không cần avformat, không thêm DLL nào, chạy giống
/// nhau trên Windows 10/11. Dữ liệu ghi thẳng vào mdat khi đang quay nên quay dài không ăn thêm bộ nhớ; moov được dựng
/// một lần lúc dừng (tệp chỉ mở được sau khi dừng — đúng hành vi thường thấy của "đang quay").
/// </summary>
public sealed class Mp4Writer
{
    /// <summary>Nhịp thời gian của track: 90000, chia hết cho 24/25/30/50/60 fps.</summary>
    public const uint Timescale = 90_000;

    readonly Stream stream;
    readonly byte[] sps, pps;
    readonly int width, height;
    readonly List<(uint Pts, int Size, bool Key, long Offset)> samples = [];
    long mdatStart;      // bắt đầu hộp mdat đang mở (0 = chưa mở)
    long lastMoovAt = -1;   // vị trí moov gần nhất (để vô hiệu hoá nó ở lần ghi sau)
    bool closed;

    public Mp4Writer(Stream stream, int width, int height, byte[] sps, byte[] pps)
    {
        this.stream = stream;
        this.width = width;
        this.height = height;
        this.sps = sps;
        this.pps = pps;
        WriteFtyp();
        OpenMdat();
    }

    void OpenMdat()
    {
        mdatStart = stream.Position;
        WriteU32(stream, 1);            // size = 1 → dùng largesize 64-bit, không giới hạn 4 GB
        WriteAscii(stream, "mdat");
        WriteU64(stream, 0);            // vá lại khi đóng hộp
    }

    /// <summary>Số khung đã ghi.</summary>
    public int SampleCount => samples.Count;

    /// <summary>Thời lượng đã ghi, giây.</summary>
    public double Seconds => DurationTicks() / (double)Timescale;

    /// <summary>
    /// Ghi một khung dạng AVCC tại mốc trình chiếu <paramref name="pts"/> (thang 90000). Mốc được giữ nguyên, kể cả khi
    /// nó không tăng: khung B hợp lệ có PTS nhảy lui trong thứ tự giải mã, và chính khoảng lệch đó thành hộp ctts.
    /// </summary>
    public void AddSample(ReadOnlySpan<byte> avcc, uint pts, bool key)
    {
        if (closed || avcc.Length == 0) return;
        if (mdatStart == 0) OpenMdat();      // sau mỗi điểm lưu, khung mới mở hộp mdat mới
        var offset = stream.Position;
        stream.Write(avcc);
        samples.Add((pts, avcc.Length, key, offset));
    }

    /// <summary>
    /// Ghi moov ngay bây giờ để tệp đọc được **trong khi vẫn đang ghi** — nếu ứng dụng bị đóng đột ngột, phần đã ghi tới
    /// điểm lưu cuối vẫn phát được thay vì mất trắng. Gọi định kỳ vài giây một lần; chi phí là kích thước moov.
    /// </summary>
    public void Checkpoint()
    {
        if (closed || samples.Count == 0) return;
        CloseMdat();
        WriteMoovAtEnd();
        mdatStart = 0;                       // moov chen vào giữa → khung kế tiếp mở mdat mới
    }

    /// <summary>
    /// Ghi moov mới ở cuối tệp rồi mới vô hiệu hoá moov trước (đổi loại hộp thành "free", trình phát bỏ qua).
    /// Thứ tự này là cố ý: nếu ứng dụng chết đúng lúc đang ghi moov, tệp vẫn còn moov cũ nguyên vẹn nên vẫn phát được —
    /// chỉ chậm hơn một nhịp. Không thể ghi đè tại chỗ vì sau moov còn dữ liệu khung cần giữ.
    /// </summary>
    void WriteMoovAtEnd()
    {
        var at = stream.Position;
        WriteMoov();
        var end = stream.Position;
        if (lastMoovAt >= 0)
        {
            stream.Position = lastMoovAt + 4;      // 'moov' → 'free', kích thước giữ nguyên
            WriteAscii(stream, "free");
        }
        lastMoovAt = at;
        stream.Position = end;
        stream.Flush();
    }

    void CloseMdat()
    {
        if (mdatStart == 0) return;
        var end = stream.Position;
        stream.Position = mdatStart + 8;
        WriteU64(stream, (ulong)(end - mdatStart));
        stream.Position = end;
        mdatStart = 0;
    }

    /// <summary>Vá kích thước mdat rồi ghi moov. Gọi đúng một lần; gọi lại không làm gì.</summary>
    public void Close()
    {
        if (closed) return;
        closed = true;
        CloseMdat();
        WriteMoovAtEnd();
    }

    // ------------------------------------------------------------------ moov
    void WriteMoov()
    {
        var mvhd = new List<byte> { 0, 0, 0, 0 };              // version 0, flags 0
        U32(mvhd, 0); U32(mvhd, 0);                            // creation, modification
        U32(mvhd, 1000); U32(mvhd, DurationMs());              // timescale, duration
        U32(mvhd, 0x0001_0000);                                // rate 1.0
        U16(mvhd, 0x0100); U16(mvhd, 0); U32(mvhd, 0); U32(mvhd, 0);   // volume, reserved, reserved[2]
        UnityMatrix(mvhd);
        for (var i = 0; i < 6; i++) U32(mvhd, 0);              // pre_defined[6]
        U32(mvhd, 2);                                          // next_track_ID

        var moov = new List<byte>();
        moov.AddRange(Box("mvhd", mvhd.ToArray()));
        moov.AddRange(Box("trak", Tkhd(), Mdia()));
        BoxTo(stream, "moov", moov.ToArray());
    }

    byte[] Tkhd()
    {
        var b = new List<byte> { 0, 0, 0, 7 };                 // flags: enabled | in movie | in preview
        U32(b, 0); U32(b, 0);                                  // creation, modification
        U32(b, 1);                                             // track_ID
        U32(b, 0);                                             // reserved
        U32(b, DurationMs());                                  // duration (movie timescale)
        U32(b, 0); U32(b, 0);                                  // reserved[2]
        U16(b, 0); U16(b, 0);                                  // layer, alternate_group
        U16(b, 0); U16(b, 0);                                  // volume (0 for video), reserved
        UnityMatrix(b);
        U32(b, (uint)width << 16); U32(b, (uint)height << 16); // 16.16 fixed point
        return Box("tkhd", b.ToArray());
    }

    byte[] Mdia()
    {
        var mdhd = new List<byte> { 0, 0, 0, 0 };
        U32(mdhd, 0); U32(mdhd, 0);
        U32(mdhd, Timescale); U32(mdhd, DurationTicks());
        U16(mdhd, 0x55C4);                                     // language: 'und'
        U16(mdhd, 0);

        var hdlr = new List<byte> { 0, 0, 0, 0 };
        U32(hdlr, 0);
        Ascii(hdlr, "vide");
        U32(hdlr, 0); U32(hdlr, 0); U32(hdlr, 0);
        Ascii(hdlr, "ControlPhone");
        hdlr.Add(0);

        var vmhd = new List<byte> { 0, 0, 0, 1 };              // flags 1
        U16(vmhd, 0); U16(vmhd, 0); U16(vmhd, 0); U16(vmhd, 0);

        var url = new List<byte> { 0, 0, 0, 1 };               // flags 1: dữ liệu nằm trong tệp này
        var dref = new List<byte> { 0, 0, 0, 0 };
        U32(dref, 1);
        dref.AddRange(Box("url ", url.ToArray()));
        var dinf = Box("dinf", Box("dref", dref.ToArray()));

        var stbl = new List<byte>();
        stbl.AddRange(Box("stsd", Stsd()));
        stbl.AddRange(Box("stts", Stts()));
        if (samples.Any(s => !s.Key)) stbl.AddRange(Box("stss", Stss()));
        if (samples.Any(s => s.Pts != (uint)samples.IndexOf(s) * FrameDelta())) stbl.AddRange(Box("ctts", Ctts()));
        stbl.AddRange(Box("stsc", Stsc()));
        stbl.AddRange(Box("stsz", Stsz()));
        stbl.AddRange(Box("stco", Stco()));

        var minf = new List<byte>();
        minf.AddRange(Box("vmhd", vmhd.ToArray()));
        minf.AddRange(dinf);
        minf.AddRange(Box("stbl", stbl.ToArray()));

        var mdia = new List<byte>();
        mdia.AddRange(Box("mdhd", mdhd.ToArray()));
        mdia.AddRange(Box("hdlr", hdlr.ToArray()));
        mdia.AddRange(Box("minf", minf.ToArray()));
        return Box("mdia", mdia.ToArray());
    }

    byte[] Stsd()
    {
        var avcC = new List<byte> { 1, sps[1], sps[2], sps[3], 0xFF, 0xE1 };
        U16(avcC, (ushort)sps.Length); avcC.AddRange(sps);
        avcC.Add(1); U16(avcC, (ushort)pps.Length); avcC.AddRange(pps);

        var e = new List<byte>();
        for (var i = 0; i < 6; i++) e.Add(0);                  // reserved
        U16(e, 1);                                             // data_reference_index
        U16(e, 0); U16(e, 0);                                  // pre_defined, reserved
        U32(e, 0); U32(e, 0); U32(e, 0);                       // pre_defined[3]
        U16(e, (ushort)width); U16(e, (ushort)height);
        U32(e, 0x0048_0000); U32(e, 0x0048_0000);              // 72 dpi
        U32(e, 0);                                             // reserved
        U16(e, 1);                                             // frame_count
        for (var i = 0; i < 32; i++) e.Add(0);                 // compressor name (rỗng)
        U16(e, 0x0018);                                        // depth 24
        U16(e, 0xFFFF);                                        // pre_defined -1
        e.AddRange(Box("avcC", avcC.ToArray()));

        var b = new List<byte> { 0, 0, 0, 0 };
        U32(b, 1);
        b.AddRange(Box("avc1", e.ToArray()));
        return b.ToArray();
    }

    /// <summary>
    /// Nhịp khung suy ra từ khoảng trình chiếu: (PTS cuối − PTS đầu) / (số khung − 1). Điện thoại báo PTS có jitter,
    /// nên lấy nhịp trung bình cho stts một dòng thay vì chép jitter đó vào tệp.
    /// </summary>
    uint FrameDelta()
    {
        if (samples.Count < 2) return Timescale / 30;
        var ordered = samples.Select(s => (long)s.Pts).OrderBy(x => x).ToList();
        var span = ordered[^1] - ordered[0];
        return (uint)Math.Max(1, Math.Round(span / (double)(samples.Count - 1)));
    }

    byte[] Stts()
    {
        var b = new List<byte> { 0, 0, 0, 0 };
        U32(b, 1);
        U32(b, (uint)Math.Max(1, samples.Count));
        U32(b, FrameDelta());
        return b.ToArray();
    }

    /// <summary>
    /// ctts: PTS − DTS. DTS đi đều theo thứ tự giải mã; khung B có PTS lùi lại nên lệch dương ở các khung đứng trước.
    /// Lệch âm (khi thiếu thông tin) bị kẹp về 0 — tệp vẫn phát đúng số khung và đúng thời lượng.
    /// </summary>
    byte[] Ctts()
    {
        var delta = FrameDelta();
        var runs = new List<(uint Count, uint Offset)>();
        for (var i = 0; i < samples.Count; i++)
        {
            var dts = (long)i * delta;
            var offset = (uint)Math.Max(0, samples[i].Pts - dts);
            if (runs.Count > 0 && runs[^1].Offset == offset) runs[^1] = (runs[^1].Count + 1, offset);
            else runs.Add((1, offset));
        }
        var b = new List<byte> { 0, 0, 0, 0 };
        U32(b, (uint)runs.Count);
        foreach (var (count, offset) in runs) { U32(b, count); U32(b, offset); }
        return b.ToArray();
    }

    byte[] Stss()
    {
        var keys = new List<uint>();
        for (var i = 0; i < samples.Count; i++) if (samples[i].Key) keys.Add((uint)(i + 1));
        var b = new List<byte> { 0, 0, 0, 0 };
        U32(b, (uint)keys.Count);
        foreach (var k in keys) U32(b, k);
        return b.ToArray();
    }

    byte[] Stsc()
    {
        var b = new List<byte> { 0, 0, 0, 0 };
        U32(b, 1);                                             // mỗi mẫu là một chunk
        U32(b, 1); U32(b, 1); U32(b, 1);
        return b.ToArray();
    }

    byte[] Stsz()
    {
        var b = new List<byte> { 0, 0, 0, 0 };
        U32(b, 0);                                             // 0 = kích thước riêng cho từng mẫu
        U32(b, (uint)samples.Count);
        foreach (var s in samples) U32(b, (uint)s.Size);
        return b.ToArray();
    }

    /// <summary>
    /// Bảng vị trí: một dòng cho mỗi mẫu. Cần như vậy vì sau mỗi điểm lưu, các khung nằm rải ở nhiều hộp mdat
    /// (moov được chèn vào giữa), nên không thể dùng một chunk duy nhất.
    /// </summary>
    byte[] Stco()
    {
        var b = new List<byte> { 0, 0, 0, 0 };
        U32(b, (uint)samples.Count);
        foreach (var s in samples) U32(b, (uint)s.Offset);
        return b.ToArray();
    }

    uint DurationTicks() => samples.Count == 0 ? 0 : (uint)samples.Count * FrameDelta();

    uint DurationMs() => (uint)Math.Round(DurationTicks() * 1000.0 / Timescale);

    // --------------------------------------------------------------- helpers
    void WriteFtyp()
    {
        var b = new List<byte>();
        Ascii(b, "isom");
        U32(b, 0x200);
        foreach (var brand in new[] { "isom", "iso2", "avc1", "mp41" }) Ascii(b, brand);
        BoxTo(stream, "ftyp", b.ToArray());
    }

    static void UnityMatrix(List<byte> b)
    {
        U32(b, 0x0001_0000); U32(b, 0); U32(b, 0);
        U32(b, 0); U32(b, 0x0001_0000); U32(b, 0);
        U32(b, 0); U32(b, 0); U32(b, 0x4000_0000);
    }

    static byte[] Box(string type, params byte[][] parts)
    {
        var size = 8 + parts.Sum(p => p.Length);
        var b = new byte[size];
        BinaryPrimitives.WriteInt32BigEndian(b, size);
        Encoding.ASCII.GetBytes(type, b.AsSpan(4, 4));
        var at = 8;
        foreach (var p in parts) { p.CopyTo(b, at); at += p.Length; }
        return b;
    }

    static void BoxTo(Stream s, string type, byte[] body)
    {
        WriteU32(s, (uint)(8 + body.Length));
        WriteAscii(s, type);
        s.Write(body);
    }

    static void Ascii(List<byte> b, string s) => b.AddRange(Encoding.ASCII.GetBytes(s));
    static void U16(List<byte> b, ushort v) { b.Add((byte)(v >> 8)); b.Add((byte)v); }
    static void U32(List<byte> b, uint v) { b.Add((byte)(v >> 24)); b.Add((byte)(v >> 16)); b.Add((byte)(v >> 8)); b.Add((byte)v); }
    static void WriteU32(Stream s, uint v) { Span<byte> t = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(t, v); s.Write(t); }
    static void WriteU64(Stream s, ulong v) { Span<byte> t = stackalloc byte[8]; BinaryPrimitives.WriteUInt64BigEndian(t, v); s.Write(t); }
    static void WriteAscii(Stream s, string v) => s.Write(Encoding.ASCII.GetBytes(v));
}

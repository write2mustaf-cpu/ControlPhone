using System.IO;
using System.Text;

namespace ControlPhone.Video;

/// <summary>
/// Ghi MP4 phân mảnh (fragmented MP4) cho một luồng H.264، bằng mã quản lý thuần: không avformat, không DLL mới.
///
/// Mỗi ~1 giây (30 khung) là một cặp <c>moof</c>+<c>mdat</c> tự mang theo chỉ mục của nó. Ba hệ quả thực tế:
/// <list type="bullet">
/// <item>tệp phát được **trong lúc vẫn đang ghi** — trình phát đọc tới mảnh cuối đã ghi xong;</item>
/// <item>ứng dụng chết đột ngột chỉ mất tối đa một mảnh (~1 giây), không phải cả tệp;</item>
/// <item>bộ nhớ không tăng theo độ dài bản ghi: chỉ 30 khung đang chờ được giữ, không có bảng mẫu khổng lồ.</item>
/// </list>
/// </summary>
public sealed class Mp4Writer
{
    /// <summary>Nhịp thời gian của track: 90000, chia hết cho 24/25/30/50/60 fps.</summary>
    public const uint Timescale = 90_000;

    /// <summary>Số khung trong một mảnh (~1 giây ở 30 fps).</summary>
    public const int FragmentSamples = 30;

    const uint FlagSync = 0x0200_0000;      // depends_on = 2 (I-frame)
    const uint FlagNonSync = 0x0101_0000;   // depends_on = 1, is_non_sync_sample = 1

    readonly Stream stream;
    readonly byte[] sps, pps;
    readonly int width, height;
    readonly List<(byte[] Data, uint Pts, bool Key)> pending = [];
    long dtsTicks;
    long deltaTicks;
    uint lastPts;
    bool hasPts;
    uint sequence;
    bool closed;

    public Mp4Writer(Stream stream, int width, int height, byte[] sps, byte[] pps)
    {
        this.stream = stream;
        this.width = width;
        this.height = height;
        this.sps = sps;
        this.pps = pps;
        WriteFtyp();
        WriteMoov();
    }

    /// <summary>Số khung đã ghi (kể cả khung còn trong mảnh đang mở).</summary>
    public int SampleCount { get; private set; }

    /// <summary>Thời lượng đã ghi, giây.</summary>
    public double Seconds => SampleCount == 0 ? 0 : SampleCount * Delta() / (double)Timescale;

    /// <summary>Số mảnh đã ghi xong.</summary>
    public uint Fragments => sequence;

    /// <summary>
    /// Thêm một khung AVCC tại mốc trình chiếu <paramref name="pts"/>. Mốc được giữ nguyên kể cả khi nhảy lui: khung B
    /// hợp lệ có PTS lùi trong thứ tự giải mã, và chính khoảng lệch đó đi vào trường composition offset của <c>trun</c>.
    /// </summary>
    public void AddSample(ReadOnlySpan<byte> avcc, uint pts, bool key)
    {
        if (closed || avcc.Length == 0) return;
        if (hasPts)
        {
            var candidate = (long)pts - lastPts;
            // PTS nhảy lui là khung B, không phải nhịp khung → chỉ cập nhật khi hiệu số dương và hợp lý (≤ 6 fps)
            if (candidate > 0 && candidate <= Timescale / 6)
                deltaTicks = deltaTicks == 0 ? candidate : (deltaTicks * 3 + candidate) / 4;
        }
        lastPts = pts;
        hasPts = true;
        pending.Add((avcc.ToArray(), pts, key));
        SampleCount++;
        if (pending.Count >= FragmentSamples) FlushFragment();
    }

    /// <summary>Ghi ngay mảnh đang mở để trình phát đọc được tới thời điểm này. Gọi khi người dùng dừng.</summary>
    public void Checkpoint() => FlushFragment();

    /// <summary>Ghi mảnh cuối. Gọi đúng một lần; gọi lại không làm gì.</summary>
    public void Close()
    {
        if (closed) return;
        closed = true;
        FlushFragment();
        stream.Flush();
    }

    long Delta() => deltaTicks > 0 ? deltaTicks : Timescale / 30;

    // -------------------------------------------------------------- mảnh
    void FlushFragment()
    {
        if (pending.Count == 0) return;
        var count = pending.Count;
        var delta = Delta();
        var baseDts = (ulong)dtsTicks;
        var dts = dtsTicks;

        var tfhd = new List<byte> { 0, 0, 0x02, 0 };            // flags 0x020000: default-base-is-moof
        U32(tfhd, 1);                                           // track_ID

        var tfdt = new List<byte> { 1, 0, 0, 0 };               // version 1 → baseMediaDecodeTime 64-bit
        U64(tfdt, baseDts);

        var trun = new List<byte> { 1, 0, 0x0F };               // version 1; flags: data-offset | duration | size | flags | composition offset
        trun.Add(0x01);                                         // 0x000001 + 0x000100 + 0x000200 + 0x000400 + 0x000800
        U32(trun, (uint)count);
        U32(trun, 0);                                           // data_offset — vá sau khi biết kích thước moof
        foreach (var s in pending)
        {
            U32(trun, (uint)delta);
            U32(trun, (uint)s.Data.Length);
            U32(trun, s.Key ? FlagSync : FlagNonSync);
            U32(trun, unchecked((uint)((long)s.Pts - dts)));     // composition offset (có dấu, v1)
            dts += delta;
        }

        var mfhd = new List<byte> { 0, 0, 0, 0 };
        U32(mfhd, ++sequence);

        var traf = Box("traf", Box("tfhd", tfhd.ToArray()), Box("tfdt", tfdt.ToArray()), Box("trun", trun.ToArray()));
        var moofBody = Concat(Box("mfhd", mfhd.ToArray()), traf);
        var moof = Box("moof", moofBody);
        var dataOffset = (uint)(moof.Length + 16);              // sau moof và header mdat 16 byte (largesize)

        // vá data_offset: 4 (version+flags) + 4 (sample_count) rồi tới trường đầu tiên của trun
        var trunAt = FindBox(moof, "trun");
        WriteU32At(moof, trunAt + 8 + 8, dataOffset);

        stream.Write(moof);
        var mdatAt = stream.Position;
        WriteU32(stream, 1);                                    // largesize: bản ghi dài không bị giới hạn 4 GB
        WriteAscii(stream, "mdat");
        WriteU64(stream, 0);
        foreach (var s in pending) stream.Write(s.Data);
        var end = stream.Position;
        stream.Position = mdatAt + 8;
        WriteU64(stream, (ulong)(end - mdatAt));
        stream.Position = end;
        stream.Flush();

        dtsTicks += (long)count * delta;
        pending.Clear();
    }

    static int FindBox(byte[] buf, string type)
    {
        for (var i = 4; i + 4 <= buf.Length; i++)
            if (buf[i] == (byte)type[0] && buf[i + 1] == (byte)type[1] && buf[i + 2] == (byte)type[2] && buf[i + 3] == (byte)type[3])
                return i - 4;
        return -1;
    }

    static void WriteU32At(byte[] buf, int at, uint value)
    {
        buf[at] = (byte)(value >> 24); buf[at + 1] = (byte)(value >> 16);
        buf[at + 2] = (byte)(value >> 8); buf[at + 3] = (byte)value;
    }

    // -------------------------------------------------------------- moov
    void WriteMoov()
    {
        var mvhd = new List<byte> { 0, 0, 0, 0 };
        U32(mvhd, 0); U32(mvhd, 0);                            // creation, modification
        U32(mvhd, 1000); U32(mvhd, 0);                         // timescale, duration 0 (phân mảnh: độ dài do các mảnh quyết định)
        U32(mvhd, 0x0001_0000);                                // rate 1.0
        U16(mvhd, 0x0100); U16(mvhd, 0); U32(mvhd, 0); U32(mvhd, 0);
        UnityMatrix(mvhd);
        for (var i = 0; i < 6; i++) U32(mvhd, 0);
        U32(mvhd, 2);                                          // next_track_ID

        var trex = new List<byte> { 0, 0, 0, 0 };
        U32(trex, 1);                                          // track_ID
        U32(trex, 1);                                          // default_sample_description_index
        U32(trex, 0); U32(trex, 0); U32(trex, 0);              // duration, size, flags mặc định

        var moov = new List<byte>();
        moov.AddRange(Box("mvhd", mvhd.ToArray()));
        moov.AddRange(Box("trak", Tkhd(), Mdia()));
        moov.AddRange(Box("mvex", Box("trex", trex.ToArray())));
        BoxTo(stream, "moov", moov.ToArray());
    }

    byte[] Tkhd()
    {
        var b = new List<byte> { 0, 0, 0, 7 };                 // enabled | in movie | in preview
        U32(b, 0); U32(b, 0);
        U32(b, 1);                                             // track_ID
        U32(b, 0);
        U32(b, 0);                                             // duration 0
        U32(b, 0); U32(b, 0);
        U16(b, 0); U16(b, 0);
        U16(b, 0); U16(b, 0);
        UnityMatrix(b);
        U32(b, (uint)width << 16); U32(b, (uint)height << 16);
        return Box("tkhd", b.ToArray());
    }

    byte[] Mdia()
    {
        var mdhd = new List<byte> { 0, 0, 0, 0 };
        U32(mdhd, 0); U32(mdhd, 0);
        U32(mdhd, Timescale); U32(mdhd, 0);                    // duration 0
        U16(mdhd, 0x55C4);                                     // 'und'
        U16(mdhd, 0);

        var hdlr = new List<byte> { 0, 0, 0, 0 };
        U32(hdlr, 0);
        Ascii(hdlr, "vide");
        U32(hdlr, 0); U32(hdlr, 0); U32(hdlr, 0);
        Ascii(hdlr, "ControlPhone");
        hdlr.Add(0);

        var vmhd = new List<byte> { 0, 0, 0, 1 };
        U16(vmhd, 0); U16(vmhd, 0); U16(vmhd, 0); U16(vmhd, 0);

        var url = new List<byte> { 0, 0, 0, 1 };
        var dref = new List<byte> { 0, 0, 0, 0 };
        U32(dref, 1);
        dref.AddRange(Box("url ", url.ToArray()));
        var dinf = Box("dinf", Box("dref", dref.ToArray()));

        // stbl rỗng: mọi bảng mẫu nằm trong các mảnh, không ở đây
        var stbl = Concat(Box("stsd", Stsd()), Box("stts", EmptyTable()), Box("stsc", EmptyTable()),
                          Box("stsz", new byte[] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }), Box("stco", EmptyTable()));

        var minf = Concat(Box("vmhd", vmhd.ToArray()), dinf, Box("stbl", stbl));
        return Box("mdia", Concat(Box("mdhd", mdhd.ToArray()), Box("hdlr", hdlr.ToArray()), Box("minf", minf)));
    }

    static byte[] EmptyTable() => new byte[] { 0, 0, 0, 0, 0, 0, 0, 0 };   // version+flags, entry_count = 0

    byte[] Stsd()
    {
        var avcC = new List<byte> { 1, sps[1], sps[2], sps[3], 0xFF, 0xE1 };
        U16(avcC, (ushort)sps.Length); avcC.AddRange(sps);
        avcC.Add(1); U16(avcC, (ushort)pps.Length); avcC.AddRange(pps);

        var e = new List<byte>();
        for (var i = 0; i < 6; i++) e.Add(0);
        U16(e, 1);                                             // data_reference_index
        U16(e, 0); U16(e, 0);
        U32(e, 0); U32(e, 0); U32(e, 0);
        U16(e, (ushort)width); U16(e, (ushort)height);
        U32(e, 0x0048_0000); U32(e, 0x0048_0000);              // 72 dpi
        U32(e, 0);
        U16(e, 1);                                             // frame_count
        for (var i = 0; i < 32; i++) e.Add(0);
        U16(e, 0x0018);                                        // depth
        U16(e, 0xFFFF);
        e.AddRange(Box("avcC", avcC.ToArray()));

        var b = new List<byte> { 0, 0, 0, 0 };
        U32(b, 1);
        b.AddRange(Box("avc1", e.ToArray()));
        return b.ToArray();
    }

    void WriteFtyp()
    {
        var b = new List<byte>();
        Ascii(b, "isom");
        U32(b, 512);
        Ascii(b, "isom"); Ascii(b, "iso2"); Ascii(b, "avc1"); Ascii(b, "mp41");
        BoxTo(stream, "ftyp", b.ToArray());
    }

    // -------------------------------------------------------------- tiện ích
    static byte[] Concat(params byte[][] parts)
    {
        var total = 0;
        foreach (var p in parts) total += p.Length;
        var b = new byte[total];
        var at = 0;
        foreach (var p in parts) { Buffer.BlockCopy(p, 0, b, at, p.Length); at += p.Length; }
        return b;
    }

    static byte[] Box(string type, params byte[][] children)
    {
        var body = Concat(children);
        var b = new byte[8 + body.Length];
        WriteU32At(b, 0, (uint)b.Length);
        Encoding.ASCII.GetBytes(type, 0, 4, b, 4);
        Buffer.BlockCopy(body, 0, b, 8, body.Length);
        return b;
    }

    static void BoxTo(Stream s, string type, byte[] body) => s.Write(Box(type, body));

    static void UnityMatrix(List<byte> b)
    {
        U32(b, 0x0001_0000); U32(b, 0); U32(b, 0);
        U32(b, 0); U32(b, 0x0001_0000); U32(b, 0);
        U32(b, 0); U32(b, 0); U32(b, 0x4000_0000);
    }

    static void U16(List<byte> b, ushort v) { b.Add((byte)(v >> 8)); b.Add((byte)v); }

    static void U32(List<byte> b, uint v)
    {
        b.Add((byte)(v >> 24)); b.Add((byte)(v >> 16)); b.Add((byte)(v >> 8)); b.Add((byte)v);
    }

    static void U64(List<byte> b, ulong v)
    {
        for (var shift = 56; shift >= 0; shift -= 8) b.Add((byte)(v >> shift));
    }

    static void Ascii(List<byte> b, string s) => b.AddRange(Encoding.ASCII.GetBytes(s));

    static void WriteU32(Stream s, uint v)
    {
        s.WriteByte((byte)(v >> 24)); s.WriteByte((byte)(v >> 16)); s.WriteByte((byte)(v >> 8)); s.WriteByte((byte)v);
    }

    static void WriteAscii(Stream s, string v) => s.Write(Encoding.ASCII.GetBytes(v));

    static void WriteU64(Stream s, ulong v)
    {
        for (var shift = 56; shift >= 0; shift -= 8) s.WriteByte((byte)(v >> shift));
    }
}

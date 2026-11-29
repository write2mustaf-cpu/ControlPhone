using System.Buffers.Binary;
using System.IO;

namespace ControlPhone.Video;

/// <summary>
/// Đọc một luồng Annex B (scrcpy gửi khung H.264 dạng start code) và đổi sang dạng MP4 cần: mỗi NAL có tiền tố 4 byte
/// độ dài. Thuần tuý, không cấp phát theo từng khung khi kích thước không đổi — chạy được trong kiểm thử.
/// </summary>
public static class Avcc
{
    /// <summary>
    /// Gom các NAL trong <paramref name="annexB"/> vào <paramref name="sink"/> dạng [len][NAL]. Bỏ qua NAL tập tham số
    /// (SPS 7 / PPS 8) vì chúng đã nằm trong avcC. Trả về số NAL đã ghi và cờ "có IDR" qua <paramref name="keyframe"/>.
    /// </summary>
    public static int Convert(ReadOnlySpan<byte> annexB, List<byte> sink, out bool keyframe)
    {
        keyframe = false;
        var n = 0;
        var i = 0;
        while (i < annexB.Length)
        {
            var start = FindStart(annexB, i, out var codeLen);
            if (start < 0) break;
            var body = start + codeLen;
            var next = FindStart(annexB, body, out _);
            var end = next < 0 ? annexB.Length : next;
            // mã hoá được phép đệm zero trước start code kế: cắt chúng khỏi NAL này
            while (end - 1 > body && annexB[end - 1] == 0) end--;
            if (end > body)
            {
                var type = annexB[body] & 0x1F;
                if (type != 7 && type != 8)
                {
                    if (type == 5) keyframe = true;
                    var len = end - body;
                    Span<byte> prefix = stackalloc byte[4];
                    BinaryPrimitives.WriteInt32BigEndian(prefix, len);
                    foreach (var b in prefix) sink.Add(b);
                    for (var k = body; k < end; k++) sink.Add(annexB[k]);
                    n++;
                }
            }
            if (next < 0) break;
            i = next;
        }
        return n;
    }

    /// <summary>Vị trí bắt đầu NAL kế tiếp (sau start code), -1 nếu hết. codeLen = 3 hoặc 4.</summary>
    public static int FindStart(ReadOnlySpan<byte> b, int from, out int codeLen)
    {
        codeLen = 0;
        for (var i = from; i + 2 < b.Length; i++)
        {
            if (b[i] != 0 || b[i + 1] != 0) continue;
            if (b[i + 2] == 1) { codeLen = 3; return i; }
            if (i + 3 < b.Length && b[i + 2] == 0 && b[i + 3] == 1) { codeLen = 4; return i; }
        }
        return -1;
    }

    /// <summary>Tách SPS và PPS (đã bỏ start code) khỏi gói cấu hình của scrcpy; dùng để dựng hộp avcC.</summary>
    public static (byte[]? Sps, byte[]? Pps) ParameterSets(ReadOnlySpan<byte> annexB)
    {
        byte[]? sps = null, pps = null;
        var i = 0;
        while (i < annexB.Length)
        {
            var start = FindStart(annexB, i, out var codeLen);
            if (start < 0) break;
            var body = start + codeLen;
            var next = FindStart(annexB, body, out _);
            var end = next < 0 ? annexB.Length : next;
            while (end > body && annexB[end - 1] == 0) end--;
            if (end > body)
            {
                var type = annexB[body] & 0x1F;
                if (type == 7 && sps == null) sps = annexB[body..end].ToArray();
                else if (type == 8 && pps == null) pps = annexB[body..end].ToArray();
            }
            if (next < 0) break;
            i = next;
        }
        return (sps, pps);
    }
}

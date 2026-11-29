namespace ControlPhone.Core;

/// <summary>
/// Giải phóng tài nguyên native của một máy: bộ giải mã FFmpeg, phiên scrcpy, phiên cứu hộ.
/// <see cref="Video.H264Decoder"/> không có finalizer — chỉ bỏ tham chiếu là bộ nhớ của AVCodecContext và các khung
/// av_malloc'd không bao giờ được trả lại. Máy rời danh sách (Wi-Fi đổi địa chỉ, "Xoá máy mất kết nối") mà không đi qua
/// đây thì mỗi máy để lại vài MB tới khi thoát app.
/// </summary>
public static class MediaRelease
{
    /// <summary>
    /// Dispose từng mục, bỏ qua null, và không để một mục lỗi chặn các mục còn lại — một phiên đã chết không được giữ
    /// các phiên khác trong bộ nhớ. Trả về số mục đã giải phóng.
    /// </summary>
    public static int All(params IDisposable?[] items)
    {
        var n = 0;
        foreach (var item in items)
        {
            if (item == null) continue;
            try { item.Dispose(); n++; }
            catch { /* đã đóng hoặc đang đóng ở luồng khác */ }
        }
        return n;
    }
}

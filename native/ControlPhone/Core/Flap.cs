using System.Collections.Concurrent;

namespace ControlPhone.Core;

/// <summary>
/// Phát hiện máy "nhấp nháy": lên/xuống liên tục. Triệu chứng này gần như luôn là cáp, cổng USB hoặc Wi-Fi yếu — không phải
/// lỗi phần mềm — nhưng nếu không nhận ra, nó hiện ra dưới dạng "ứng dụng treo" vì mỗi lần mất kết nối lại dựng lại phiên.
/// Hàm quyết định là thuần (dùng được trong kiểm thử), phần ghi nhận chỉ giữ vòng 32 mốc thời gian cho mỗi máy.
/// </summary>
public static class Flap
{
    /// <summary>Cửa sổ quan sát: 10 phút.</summary>
    public const long WindowMs = 10 * 60_000;

    /// <summary>Số lần mất kết nối trong cửa sổ để coi là nhấp nháy.</summary>
    public const int Threshold = 4;

    /// <summary>Mỗi máy chỉ giữ ngần này mốc gần nhất — cấu trúc phải có trần để chạy hàng giờ không phình.</summary>
    public const int MaxSamples = 32;

    static readonly ConcurrentDictionary<string, long[]> samples = new(StringComparer.Ordinal);
    static readonly ConcurrentDictionary<string, int> next = new(StringComparer.Ordinal);

    /// <summary>Ghi một lần mất kết nối (gọi ở nơi máy chuyển sang offline/error).</summary>
    public static void Note(string deviceId, long nowMs)
    {
        if (string.IsNullOrEmpty(deviceId)) return;
        var ring = samples.GetOrAdd(deviceId, _ => new long[MaxSamples]);
        var i = next.AddOrUpdate(deviceId, 0, (_, v) => (v + 1) % MaxSamples);
        ring[i] = nowMs;
    }

    /// <summary>Đếm số lần mất kết nối trong cửa sổ, không cần sắp xếp lại.</summary>
    public static int CountWithin(string deviceId, long nowMs)
    {
        if (!samples.TryGetValue(deviceId, out var ring)) return 0;
        var c = 0;
        foreach (var t in ring) if (t > 0 && nowMs - t <= WindowMs) c++;
        return c;
    }

    /// <summary>Máy có đang nhấp nháy không (đủ ngưỡng trong cửa sổ).</summary>
    public static bool IsFlapping(string deviceId, long nowMs) => CountWithin(deviceId, nowMs) >= Threshold;

    /// <summary>
    /// Câu kết luận cho người dùng: nguyên nhân thường gặp + việc cần làm. Trả null khi máy ổn định — không làm nhiễu
    /// nhật ký bằng những dòng "không có gì bất thường".
    /// </summary>
    public static string? Verdict(string deviceId, string name, long nowMs)
    {
        var n = CountWithin(deviceId, nowMs);
        if (n < Threshold) return null;
        return $"{name}: lost the connection {n} times in the last {WindowMs / 60_000} minutes. " +
               "That is a cable, USB port/hub or Wi-Fi problem, not ControlPhone: try another port (no unpowered hub), " +
               "another cable, or put the phone on a stable Wi-Fi. Reconnects are being slowed down for this phone so the rest stay smooth.";
    }

    /// <summary>Xoá lịch sử của một máy (khi người dùng bấm "làm mới"/gỡ máy).</summary>
    public static void Reset(string deviceId)
    {
        samples.TryRemove(deviceId, out _);
        next.TryRemove(deviceId, out _);
    }

    /// <summary>Số máy đang được theo dõi — chỉ để kiểm tra rò rỉ bộ nhớ.</summary>
    public static int Tracked => samples.Count;
}

namespace ControlPhone.Ai;

/// <summary>
/// Kế hoạch thử lại khi nhà cung cấp AI trả lỗi tạm thời. Tách khỏi HttpClient để kiểm thử được: quyết định "có thử lại
/// không" và "chờ bao lâu" là hai hàm thuần.
/// </summary>
public static class AiRetry
{
    /// <summary>Tổng số lần gửi cho một yêu cầu (1 lần đầu + 2 lần thử lại).</summary>
    public const int MaxAttempts = 3;

    /// <summary>Chờ tối đa giữa hai lần gửi, kể cả khi nhà cung cấp xin chờ lâu hơn.</summary>
    public const int MaxDelayMs = 30_000;

    /// <summary>Mức chờ cơ sở; mỗi lần thử lại nhân đôi.</summary>
    public const int BaseDelayMs = 600;

    /// <summary>
    /// Lỗi tạm thời: quá tải, giới hạn tốc độ, cổng vào/cổng sau của nhà cung cấp hỏng. 529 là mã "overloaded" của Anthropic.
    /// 408 (hết thời gian chờ) và 425 (quá sớm) cũng đáng thử lại. Mọi 4xx khác là lỗi của yêu cầu: thử lại chỉ tốn tiền.
    /// </summary>
    public static bool Transient(int status) =>
        status is 408 or 425 or 429 or 500 or 502 or 503 or 504 or 529;

    /// <summary>Chờ trước lần thử lại thứ <paramref name="attempt"/> (0 = ngay sau lần gửi đầu).</summary>
    public static int DelayMs(int attempt, int? retryAfterSeconds = null, int jitterMs = 0)
    {
        if (retryAfterSeconds is { } s)
            return Math.Clamp((int)Math.Min(s * 1000L, MaxDelayMs), 0, MaxDelayMs);
        var exp = BaseDelayMs * (1 << Math.Clamp(attempt, 0, 5));
        return Math.Clamp(exp + Math.Abs(jitterMs % 250), 0, MaxDelayMs);
    }

    /// <summary>Đọc header <c>Retry-After</c>: số giây, hoặc ngày HTTP (một số dịch vụ dùng dạng này).</summary>
    public static int? ParseRetryAfter(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        value = value.Trim();
        if (int.TryParse(value, out var secs)) return Math.Clamp(secs, 0, 3600);
        if (double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var frac))
            return Math.Clamp((int)Math.Ceiling(frac), 0, 3600);
        if (DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var at))
            return Math.Clamp((int)Math.Ceiling((at - DateTimeOffset.UtcNow).TotalSeconds), 0, 3600);
        return null;
    }

    /// <summary>Câu thông báo khi đã hết lượt thử, để người dùng biết đã thử mấy lần chứ không tưởng là lỗi tức thời.</summary>
    public static string GiveUpNote(int attempts, int status) =>
        attempts > 1 ? $" (tried {attempts}× · HTTP {status})" : status > 0 ? $" (HTTP {status})" : "";
}

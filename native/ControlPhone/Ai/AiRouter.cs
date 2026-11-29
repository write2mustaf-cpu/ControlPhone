namespace ControlPhone.Ai;

/// <summary>
/// Chọn thứ tự nhà cung cấp cho một yêu cầu. Tách khỏi mạng và khỏi DPAPI để kiểm thử được: người gọi đưa vào danh sách
/// nhà cung cấp đã cấu hình, router chỉ quyết định thử ai trước ai sau.
/// </summary>
public static class AiRouter
{
    /// <summary>Số nhà cung cấp thử tối đa cho một yêu cầu — đủ để vượt một dịch vụ sập, không đủ để đốt hạn mức của cả bốn.</summary>
    public const int MaxCandidates = 3;

    /// <summary>Nhà cung cấp vừa lỗi bị đẩy xuống cuối trong khoảng này (nhưng không bị loại: mất mạng thì thử lại vẫn hơn).</summary>
    public static readonly TimeSpan FailureCooldown = TimeSpan.FromMinutes(5);

    /// <summary>Địa chỉ chạy trên máy người dùng (Ollama, LM Studio…) không cần khoá.</summary>
    public static bool IsLocal(AiProvider p) =>
        p.BaseUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase) ||
        p.BaseUrl.Contains("127.0.0.1", StringComparison.Ordinal) ||
        p.BaseUrl.Contains("[::1]", StringComparison.Ordinal);

    /// <summary>Có đủ thông tin để gửi thử: địa chỉ, tên model, và khoá (trừ khi chạy trên máy).</summary>
    public static bool Usable(AiProvider p) =>
        !string.IsNullOrWhiteSpace(p.BaseUrl) && !string.IsNullOrWhiteSpace(p.Model) && (p.HasKey || IsLocal(p));

    /// <summary>Vừa lỗi trong thời gian gần đây (dùng để xếp sau, không để loại).</summary>
    public static bool RecentlyFailed(AiProvider p, DateTime now) =>
        !string.IsNullOrEmpty(p.LastError) && p.LastErrorAt is { } at && now - at < FailureCooldown;

    /// <summary>
    /// Thứ tự thử: nhà cung cấp đang dùng → nhà cung cấp mặc định → các nhà cung cấp khác đang dùng được (ưu tiên cái vừa
    /// thành công gần nhất). Nhà cung cấp đang trong thời gian lỗi bị đẩy xuống cuối danh sách.
    /// </summary>
    public static List<AiProvider> Chain(IEnumerable<AiProvider> all, string? preferredId, DateTime now)
    {
        var usable = all.Where(Usable).ToList();
        var preferred = usable.FirstOrDefault(p => p.Id == preferredId);
        var fallbackDefault = usable.FirstOrDefault(p => p.IsDefault);
        var rest = usable
            .Where(p => p != preferred && p != fallbackDefault)
            .OrderBy(p => RecentlyFailed(p, now) ? 1 : 0)
            .ThenByDescending(p => p.LastOk ?? DateTime.MinValue)
            .ThenByDescending(p => p.Requests)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var chain = new List<AiProvider>(Math.Min(usable.Count, MaxCandidates));
        if (preferred != null) chain.Add(preferred);
        if (fallbackDefault != null) chain.Add(fallbackDefault);
        chain.AddRange(rest);
        return chain.Take(MaxCandidates).ToList();
    }

    /// <summary>Dòng trạng thái khi chuyển sang nhà cung cấp dự phòng (thuần, để kiểm thử và để ghi nhật ký).</summary>
    public static string FallbackStatus(int index, int total, string name) =>
        index <= 0 ? "thinking" : $"fallback {index + 1}/{total} → {name}";
}

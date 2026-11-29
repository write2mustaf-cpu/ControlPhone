using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ControlPhone.Ai;

/// <summary>Một dòng trong sổ kiểm toán: AI đã gọi công cụ nào, trên máy nào, mất bao lâu, kết quả ra sao.</summary>
public sealed record AiAuditEntry(
    DateTime At, string Chat, string Provider, string Model, string Tool, bool Ok, long Ms, string Summary, string Args)
{
    public override string ToString() =>
        $"{At:yyyy-MM-dd HH:mm:ss}  {(Ok ? "ok  " : "FAIL")}  {Tool,-22} {Ms,6} ms  {Summary}";
}

/// <summary>
/// Sổ kiểm toán cho mọi việc trợ lý AI thực sự làm trên máy người dùng: một dòng JSON cho mỗi lần chạy công cụ, ghi nối
/// tiếp vào data/ai/audit.jsonl và tự xoay vòng khi quá 1 MB. Không bao giờ ghi khoá API: tham số được che trước khi ghi.
/// Mọi thao tác đều nuốt lỗi IO — sổ kiểm toán không được phép làm hỏng cuộc hội thoại hay treo giao diện.
/// </summary>
public static class AiAudit
{
    public const int MaxFileBytes = 1_000_000;
    public const int TailDefault = 40;

    static readonly object Gate = new();
    static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    static readonly Regex[] Secrets =
    [
        new(@"sk-[A-Za-z0-9_\-]{8,}", RegexOptions.Compiled),
        new(@"AIza[0-9A-Za-z_\-]{16,}", RegexOptions.Compiled),
        new(@"(?i)bearer\s+[A-Za-z0-9._\-]{8,}", RegexOptions.Compiled),
        new(@"(?i)(""?(?:api[_-]?key|token|secret|password)""?)\s*[:=]\s*""?[^\s"",}]{6,}""?", RegexOptions.Compiled),
        new(@"[A-Za-z0-9+\-_/]{40,}={0,2}", RegexOptions.Compiled),
    ];

    public static string Dir => Path.Combine(Core.Store.DataDir, "ai");
    public static string File => Path.Combine(Dir, "audit.jsonl");
    static string Rotated => Path.Combine(Dir, "audit.1.jsonl");

    /// <summary>Che mọi thứ trông như khoá/bí mật trước khi ghi (kể cả khi người dùng dán khoá vào tham số công cụ).</summary>
    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var s = text;
        foreach (var re in Secrets) s = re.Replace(s, m => m.Groups.Count > 1 && m.Groups[1].Success && m.Value.Contains('"') ? $"{m.Groups[1].Value}\": \"***\"" : "***");
        return s.Length > 600 ? s[..600] + "…" : s;
    }

    public static AiAuditEntry Record(string chat, string provider, string model, string tool, string args, bool ok, long ms, string summary)
    {
        var e = new AiAuditEntry(DateTime.Now, chat, provider, model, tool, ok, ms, Redact(summary), Redact(args));
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Dir);
                if (new FileInfo(File) is { Exists: true } fi && fi.Length > MaxFileBytes)
                    System.IO.File.Move(File, Rotated, overwrite: true);
                System.IO.File.AppendAllText(File, JsonSerializer.Serialize(e, Json) + Environment.NewLine);
            }
            catch { /* sổ kiểm toán không được phá hội thoại */ }
        }
        return e;
    }

    /// <summary>Các dòng gần nhất, mới nhất ở cuối. Đọc cả tệp đã xoay vòng nếu tệp hiện tại chưa đủ.</summary>
    public static List<AiAuditEntry> Tail(int count = TailDefault)
    {
        count = Math.Clamp(count, 1, 500);
        var list = new List<AiAuditEntry>();
        lock (Gate)
        {
            foreach (var path in new[] { Rotated, File })
            {
                if (!System.IO.File.Exists(path)) continue;
                try
                {
                    var lines = System.IO.File.ReadAllLines(path);
                    list.AddRange(lines.Where(l => l.Length > 2).Select(Parse).OfType<AiAuditEntry>());
                }
                catch { }
            }
        }
        return list.Count <= count ? list : list.Skip(list.Count - count).ToList();
    }

    static AiAuditEntry? Parse(string line)
    {
        try { return JsonSerializer.Deserialize<AiAuditEntry>(line, Json); }
        catch { return null; }
    }

    public static int Count() => Tail(500).Count;

    /// <summary>Xoá sổ kiểm toán (người dùng có quyền xoá dữ liệu của chính mình).</summary>
    public static void Clear()
    {
        lock (Gate)
        {
            try { if (System.IO.File.Exists(File)) System.IO.File.Delete(File); } catch { }
            try { if (System.IO.File.Exists(Rotated)) System.IO.File.Delete(Rotated); } catch { }
        }
    }

    public static string Format(IReadOnlyList<AiAuditEntry> entries) =>
        entries.Count == 0 ? "(the audit log is empty)" : string.Join(Environment.NewLine, entries.Select(e => e.ToString()));
}

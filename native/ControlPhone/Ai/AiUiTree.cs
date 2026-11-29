using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace ControlPhone.Ai;

/// <summary>
/// Đọc cây giao diện Android (uiautomator) thành danh sách phần tử. Đây là con đường "chính xác" bên cạnh ảnh: mô hình
/// đọc chữ và bấm theo tên nút, không cần đoán toạ độ, không cần mô hình có thị giác, và độc lập với độ phân giải.
/// Thuần dữ liệu → kiểm thử được không cần điện thoại.
/// </summary>
public static class AiUiTree
{
    /// <summary>Một phần tử nhìn thấy được trên màn hình.</summary>
    public sealed record Node(string Text, string Desc, string Id, string Cls, bool Clickable, int Left, int Top, int Right, int Bottom)
    {
        public string Label => Text != "" ? Text : Desc;
        public int CenterX => (Left + Right) / 2;
        public int CenterY => (Top + Bottom) / 2;
        public bool IsEmpty => Right <= Left || Bottom <= Top;
    }

    static readonly Regex BoundsRx = new(@"\[(\d+),(\d+)\]\[(\d+),(\d+)\]", RegexOptions.Compiled);

    /// <summary>Đọc XML của <c>uiautomator dump</c>. XML hỏng/thiếu thì trả danh sách rỗng, không ném ngoại lệ.</summary>
    public static List<Node> Parse(string? xml)
    {
        var nodes = new List<Node>();
        if (string.IsNullOrWhiteSpace(xml)) return nodes;
        XDocument doc;
        try { doc = XDocument.Parse(xml); }
        catch
        {
            var repaired = Repair(xml);
            if (repaired == null) return nodes;
            try { doc = XDocument.Parse(repaired); } catch { return nodes; }
        }
        foreach (var e in doc.Descendants("node"))
        {
            var b = BoundsRx.Match((string?)e.Attribute("bounds") ?? "");
            if (!b.Success) continue;
            var text = ((string?)e.Attribute("text") ?? "").Trim();
            var desc = ((string?)e.Attribute("content-desc") ?? "").Trim();
            var cls = (string?)e.Attribute("class") ?? "";
            // ô nhập rỗng vẫn phải hiện ra: mô hình cần biết chỗ nào gõ được, dù nó chưa có chữ
            if (text.Length == 0 && desc.Length == 0 && cls.Contains("EditText", StringComparison.OrdinalIgnoreCase))
                text = "(input field)";
            var n = new Node(
                text,
                desc,
                (string?)e.Attribute("resource-id") ?? "",
                cls,
                string.Equals((string?)e.Attribute("clickable"), "true", StringComparison.OrdinalIgnoreCase),
                int.Parse(b.Groups[1].Value), int.Parse(b.Groups[2].Value),
                int.Parse(b.Groups[3].Value), int.Parse(b.Groups[4].Value));
            if (n.IsEmpty || n.Label.Length == 0) continue;
            // ô bao cả màn hình (khung gốc) chỉ làm nhiễu danh sách
            if (n.Left == 0 && n.Top == 0 && n.Right - n.Left >= 2000 && n.Bottom - n.Top >= 2000) continue;
            nodes.Add(n);
        }
        // trên xuống, trái sang — đúng thứ tự mắt người đọc
        nodes.Sort((a, c) => a.Top != c.Top ? a.Top.CompareTo(c.Top) : a.Left.CompareTo(c.Left));
        return nodes;
    }

    /// <summary>
    /// Sửa bản dump bị cắt giữa lúc đang ghi: giữ phần đã hoàn chỉnh, rồi đóng lại các thẻ còn mở. Nhờ vậy một lần đọc
    /// trúng lúc màn hình đang chuyển động vẫn dùng được, thay vì trả về "màn hình trống" và làm mô hình bấm mò.
    /// </summary>
    static string? Repair(string xml)
    {
        var boundary = Math.Max(xml.LastIndexOf("/>", StringComparison.Ordinal), xml.LastIndexOf("</node>", StringComparison.Ordinal));
        var head = boundary < 0 ? xml : xml[..(boundary + (xml[boundary] == '/' ? 2 : 7))];
        // thẻ đang viết dở (chưa có '>') → tự đóng nó, như thể dump đã hoàn tất phần tử đó
        if (head.LastIndexOf('<') > head.LastIndexOf('>')) head += "/>";
        var open = 0;
        foreach (Match m in Regex.Matches(head, @"</node>|<node\b[^>]*>"))
            open += m.Value.StartsWith("</", StringComparison.Ordinal) ? -1 : m.Value.EndsWith("/>", StringComparison.Ordinal) ? 0 : 1;
        if (open < 0) return null;
        return head + string.Concat(Enumerable.Repeat("</node>", open)) + "</hierarchy>";
    }

    /// <summary>Cắt id tài nguyên về tên ngắn nhất: <c>com.a:id/search</c> → <c>search</c>.</summary>
    public static string ShortId(string id)
    {
        var s = id ?? "";
        var colon = s.LastIndexOf(':');
        if (colon >= 0) s = s[(colon + 1)..];
        var slash = s.LastIndexOf('/');
        return slash >= 0 ? s[(slash + 1)..] : s;
    }

    /// <summary>
    /// Tìm phần tử theo chữ: khớp chính xác trước, rồi khớp một phần. Trả về tất cả ứng viên tốt nhất để người gọi tự
    /// quyết định (một kết quả = bấm; nhiều = hỏi lại, không đoán bừa).
    /// </summary>
    public static List<Node> Find(IReadOnlyList<Node> nodes, string query)
    {
        var q = (query ?? "").Trim();
        if (q.Length == 0) return [];
        var exact = nodes.Where(n => Eq(n.Text, q) || Eq(n.Desc, q)).ToList();
        if (exact.Count > 0) return Rank(exact);
        var part = nodes.Where(n => Has(n.Text, q) || Has(n.Desc, q)).ToList();
        return Rank(part);
    }

    /// <summary>Tìm theo id tài nguyên, ví dụ <c>com.android.settings:id/search</c> (khớp cả phần sau dấu hai chấm).</summary>
    public static List<Node> FindById(IReadOnlyList<Node> nodes, string id)
    {
        var q = (id ?? "").Trim();
        if (q.Length == 0) return [];
        return Rank(nodes.Where(n => Eq(n.Id, q) || Eq(ShortId(n.Id), ShortId(q))).ToList());
    }

    /// <summary>Nút bấm được lên trước, rồi tới phần tử nhỏ hơn (thường là nút thật, không phải khung chứa).</summary>
    static List<Node> Rank(List<Node> list) =>
        list.OrderByDescending(n => n.Clickable)
            .ThenBy(n => (long)(n.Right - n.Left) * (n.Bottom - n.Top))
            .Take(8).ToList();

    static bool Eq(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    static bool Has(string a, string b) => a.Length > 0 && a.Contains(b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Danh sách gọn cho mô hình: mỗi dòng một phần tử, có dấu ★ cho nút bấm được và toạ độ tâm theo pixel màn hình.
    /// Giới hạn số dòng để không đốt token vào một màn hình dày đặc.
    /// </summary>
    public static string Compact(IReadOnlyList<Node> nodes, int max = 60)
    {
        var sb = new StringBuilder();
        var shown = 0;
        foreach (var n in nodes)
        {
            if (shown >= max) { sb.AppendLine($"… and {nodes.Count - shown} more elements"); break; }
            var kind = n.Cls.Contains("EditText", StringComparison.OrdinalIgnoreCase) ? "field"
                : n.Cls.Contains("Button", StringComparison.OrdinalIgnoreCase) ? "button"
                : n.Clickable ? "tap" : "text";
            var text = n.Label.Length > 60 ? n.Label[..57] + "…" : n.Label;
            sb.AppendLine($"{(n.Clickable ? "★" : " ")} {text} · {kind} · {n.CenterX},{n.CenterY}");
            shown++;
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>Đổi tâm phần tử sang toạ độ chuẩn hoá 0..1 của màn hình (dùng lại đường chạm của ứng dụng).</summary>
    public static bool TryCenter(Node n, int screenW, int screenH, out double nx, out double ny)
    {
        nx = ny = 0;
        if (screenW <= 0 || screenH <= 0) return false;
        return AiVision.TryNormalize(n.CenterX, n.CenterY, screenW, screenH, out nx, out ny);
    }
}

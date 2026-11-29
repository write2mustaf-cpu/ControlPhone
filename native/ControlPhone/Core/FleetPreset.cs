using System.Text;

namespace ControlPhone.Core;

/// <summary>
/// Một mẫu hình ảnh dùng chung cho nhiều điện thoại: đặt một lần (480p/15fps cho máy yếu), rồi áp cho cả nhóm thay vì
/// chỉnh từng máy. Giá trị null = "dùng cài đặt chung", nên áp mẫu còn có tác dụng trả một máy về mức chung.
/// </summary>
public sealed class FleetPreset
{
    public string Name { get; set; } = "";
    public int? ThumbMaxSize { get; set; }
    public int? ThumbBitRate { get; set; }
    public int? ThumbFps { get; set; }
    public int? HqMaxSize { get; set; }
    public int? HqBitRate { get; set; }
    public int? HqFps { get; set; }
    /// <summary>"Chỉ nhập từ PC": tắt bàn phím trên điện thoại cho mọi máy trong mẫu.</summary>
    public bool PcKeyboard { get; set; }

    public const int MaxNameLength = 40;
    public const int MaxPresets = 40;

    /// <summary>Lý do tên không dùng được (rỗng = hợp lệ). So trùng không phân biệt hoa thường và khoảng trắng hai đầu.</summary>
    public static string ValidateName(string? name, IEnumerable<string> existing)
    {
        var n = (name ?? "").Trim();
        if (n.Length == 0) return "Tên mẫu không được để trống";
        if (n.Length > MaxNameLength) return $"Tên mẫu dài quá {MaxNameLength} ký tự";
        if (n.Any(char.IsControl)) return "Tên mẫu chứa ký tự điều khiển";
        if (existing.Any(e => string.Equals(e.Trim(), n, StringComparison.OrdinalIgnoreCase)))
            return "Đã có mẫu trùng tên này";
        return "";
    }

    /// <summary>Chụp mức ghi đè riêng của một máy thành mẫu; máy chưa đặt gì thì mẫu cũng để trống (áp vào = về mức chung).</summary>
    public static FleetPreset Capture(DeviceMeta m, string name) => new()
    {
        Name = name.Trim(),
        ThumbMaxSize = m.ThumbMaxSize,
        ThumbBitRate = m.ThumbBitRate,
        ThumbFps = m.ThumbFps,
        HqMaxSize = m.HqMaxSize,
        HqBitRate = m.HqBitRate,
        HqFps = m.HqFps,
        PcKeyboard = m.PcKeyboard,
    };

    /// <summary>Áp mẫu lên một máy. Ghi đè cả giá trị null: đó là cách trả máy về mức chung.</summary>
    public void ApplyTo(DeviceMeta m)
    {
        m.ThumbMaxSize = ThumbMaxSize;
        m.ThumbBitRate = ThumbBitRate;
        m.ThumbFps = ThumbFps;
        m.HqMaxSize = HqMaxSize;
        m.HqBitRate = HqBitRate;
        m.HqFps = HqFps;
        m.PcKeyboard = PcKeyboard;
    }

    /// <summary>Mô tả ngắn để hiện trong danh sách: "480p · 15fps · 800kbps · HQ 1080p".</summary>
    public string Describe()
    {
        var parts = new List<string>
        {
            ThumbMaxSize is int s ? $"{s}p" : "chung",
            ThumbFps is int f ? $"{f}fps" : "-",
            ThumbBitRate is int b ? $"{b / 1000}kbps" : "-",
        };
        var hq = HqMaxSize is int hs ? $"HQ {hs}p" : "";
        var text = string.Join(" · ", parts);
        if (hq != "") text += " · " + hq;
        if (PcKeyboard) text += " · bàn phím PC";
        return text;
    }

    public static FleetPreset? Find(IReadOnlyList<FleetPreset> list, string? name)
    {
        var n = (name ?? "").Trim();
        return n.Length == 0 ? null : list.FirstOrDefault(p => string.Equals(p.Name.Trim(), n, StringComparison.OrdinalIgnoreCase));
    }

    public static bool Remove(List<FleetPreset> list, string? name)
    {
        var hit = Find(list, name);
        return hit != null && list.Remove(hit);
    }
}

/// <summary>Một dòng trong tệp kê khai thiết bị (CSV).</summary>
public readonly record struct FleetRow(
    int Num, string Name, string Model, string Android, string Transport, string Address,
    string Status, int? Battery, IReadOnlyList<string> Groups, string Error);

/// <summary>
/// Xuất danh sách máy ra CSV để mở bằng Excel (có BOM UTF-8 nên tiếng Việt/Ả Rập không bị vỡ). Ô bắt đầu bằng
/// =, +, -, @ bị thêm dấu ' để Excel không chạy nó như công thức — tên máy là dữ liệu người dùng nhập.
/// </summary>
public static class FleetExport
{
    public const string Header = "num,name,model,android,transport,address,status,battery_pct,groups,error";

    /// <summary>Một ô CSV: chỉ đặt trong ngoặc kép khi cần, và luôn vô hiệu hoá công thức.</summary>
    public static string Cell(string? value)
    {
        var v = value ?? "";
        if (v.Length > 0 && (v[0] is '=' or '+' or '-' or '@' or '\t')) v = "'" + v;
        if (v.Contains('"') || v.Contains(',') || v.Contains('\n') || v.Contains('\r'))
            v = '"' + v.Replace("\"", "\"\"") + '"';
        return v;
    }

    public static string Row(FleetRow r) => string.Join(',',
        r.Num.ToString(System.Globalization.CultureInfo.InvariantCulture),
        Cell(r.Name), Cell(r.Model), Cell(r.Android), Cell(r.Transport), Cell(r.Address),
        Cell(r.Status), Cell(r.Battery?.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        Cell(string.Join(';', r.Groups)), Cell(r.Error));

    public static string Csv(IEnumerable<FleetRow> rows)
    {
        var sb = new StringBuilder(Header).Append("\r\n");
        foreach (var r in rows) sb.Append(Row(r)).Append("\r\n");
        return sb.ToString();
    }

    /// <summary>Tệp CSV có BOM để Excel nhận đúng bảng mã.</summary>
    public static byte[] Bytes(IEnumerable<FleetRow> rows) => [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(Csv(rows))];

    public static string FileName(DateTime now) => $"ControlPhone-devices-{now:yyyyMMdd-HHmm}.csv";
}

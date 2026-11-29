using System.IO;

namespace ControlPhone.Core;

/// <summary>
/// Kiểm tra một bản cài có đủ mọi thứ để chạy hay không: tệp chương trình, công cụ ADB/scrcpy, gói ngôn ngữ, tài liệu,
/// quyền ghi vào thư mục dữ liệu và dung lượng trống. Dùng cho <c>--verify</c> (CI chạy sau khi cài) và cho
/// <c>--repair</c> (tạo lại thư mục còn thiếu). Không bao giờ ném ngoại lệ: mục đích là báo lỗi rõ ràng thay vì im lặng.
/// </summary>
public static class InstallCheck
{
    public sealed record Item(bool Ok, string Name, string Detail);

    /// <summary>Tệp bắt buộc, tính từ thư mục chương trình.</summary>
    public static readonly string[] Required =
    [
        "ControlPhone.exe",
        "ControlPhone.dll",
        Path.Combine("lang", "en.js"),
        Path.Combine("lang", "ar.js"),
    ];

    /// <summary>Thành phần cần cho chức năng chính nhưng thiếu vẫn mở được ứng dụng (báo động chứ không chặn).</summary>
    public static readonly string[] Functional =
    [
        Path.Combine("scrcpy", "adb.exe"),
        Path.Combine("scrcpy", "scrcpy-server"),
        Path.Combine("docs", "WINDOWS-INSTALL.md"),
        Path.Combine("docs", "AI-ASSISTANT.md"),
    ];

    /// <summary>Dung lượng trống tối thiểu cho thư mục dữ liệu (ảnh chụp, nhật ký, hội thoại AI).</summary>
    public const long MinFreeBytes = 200L * 1024 * 1024;

    /// <summary>Kiểm tra toàn bộ đường dẫn <paramref name="root"/> (thư mục chứa ControlPhone.exe).</summary>
    public static List<Item> Verify(string root)
    {
        var items = new List<Item>();
        foreach (var rel in Required)
            items.Add(CheckFile(root, rel, required: true));
        foreach (var rel in Functional)
            items.Add(CheckFile(root, rel, required: false));

        // quyền ghi: cài trong Program Files mà không có quyền thì người dùng chỉ thấy "không lưu được cài đặt" về sau
        items.Add(CheckWritable(Store.DataDir));
        items.Add(CheckWritable(Path.Combine(Path.GetDirectoryName(Store.DataDir) ?? root, "logs")));
        items.Add(CheckSpace(Store.DataDir));
        return items;
    }

    static Item CheckFile(string root, string rel, bool required)
    {
        try
        {
            var path = Path.Combine(root, rel);
            var fi = new FileInfo(path);
            if (!fi.Exists) return new Item(false, rel, required ? "missing (required)" : "missing (feature disabled)");
            if (fi.Length == 0) return new Item(false, rel, "empty file — the download or a security tool damaged it");
            return new Item(true, rel, $"{fi.Length / 1024:N0} KB");
        }
        catch (Exception e) { return new Item(false, rel, e.GetType().Name + ": " + e.Message); }
    }

    static Item CheckWritable(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, ".write-probe");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return new Item(true, "write " + dir, "writable");
        }
        catch (Exception e) { return new Item(false, "write " + dir, "not writable: " + e.Message); }
    }

    static Item CheckSpace(string dir)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(dir)) ?? "C:\\";
            var drive = new DriveInfo(root);
            var free = drive.AvailableFreeSpace;
            var ok = free >= MinFreeBytes;
            return new Item(ok, "free space on " + root,
                ok ? $"{free / (1024.0 * 1024 * 1024):N1} GB free" : $"only {free / (1024.0 * 1024):N0} MB free ({MinFreeBytes / (1024 * 1024)} MB needed)");
        }
        catch (Exception e) { return new Item(false, "free space", e.Message); }
    }

    /// <summary>Tạo lại các thư mục mà ứng dụng cần nhưng không tạo được lúc chạy (bị diệt, quyền, đĩa đầy).</summary>
    public static List<string> Repair()
    {
        var fixedUp = new List<string>();
        foreach (var dir in new[]
                 {
                     Store.DataDir,
                     Path.Combine(Path.GetDirectoryName(Store.DataDir) ?? AppContext.BaseDirectory, "logs"),
                     Store.Settings.ScreenshotDir,
                 })
        {
            try
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                if (!Directory.Exists(dir)) { Directory.CreateDirectory(dir); fixedUp.Add("created " + dir); }
            }
            catch (Exception e) { fixedUp.Add($"could not create {dir}: {e.Message}"); }
        }
        return fixedUp;
    }

    /// <summary>Báo cáo dạng văn bản: mỗi dòng một mục, kèm tổng kết. Dùng cho <c>--verify</c> và nhật ký.</summary>
    public static string Report(IReadOnlyList<Item> items, string root)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("ControlPhone install check");
        sb.AppendLine("root: " + root);
        sb.AppendLine("data: " + Store.DataDir);
        sb.AppendLine();
        foreach (var i in items)
            sb.AppendLine($"{(i.Ok ? "OK  " : "FAIL")}  {i.Name,-34} {i.Detail}");
        var failed = items.Count(i => !i.Ok);
        var required = Required.Count(r => items.Any(i => i.Name == r && !i.Ok));
        sb.AppendLine();
        sb.AppendLine(required > 0
            ? $"NOT USABLE: {required} required file(s) missing. Reinstall ControlPhone, or check that your antivirus did not quarantine ControlPhone.exe or the lang\\ folder."
            : failed == 0
                ? "PASS: this copy is complete and writable."
                : $"PASS WITH WARNINGS: {failed} item(s) unavailable; those features are disabled but the app can start.");
        return sb.ToString();
    }

    /// <summary>Mã thoát: 0 = chạy được (kể cả có cảnh báo), 2 = thiếu tệp bắt buộc.</summary>
    public static int ExitCode(IReadOnlyList<Item> items) =>
        Required.Any(r => items.Any(i => i.Name == r && !i.Ok)) ? 2 : 0;
}

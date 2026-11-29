using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using ControlPhone.Core;

namespace ControlPhone.Ai;

/// <summary>
/// Cầu nối giữa trợ lý AI và các chức năng thật của ControlPhone. Mọi thao tác giao diện đều được MainWindow
/// thực hiện trên luồng giao diện; lớp công cụ chỉ quyết định "làm gì trên máy nào".
/// </summary>
public interface IAiHost
{
    string AppVersion { get; }
    IReadOnlyList<AiDeviceInfo> Devices();
    IReadOnlyList<string> SelectedIds();
    void SetSelection(IEnumerable<string> ids);
    string DeviceDetails(string id);
    string Diagnostics();
    string ReadLogs(int lines);
    string SettingsSnapshot();
    /// <summary>Áp dụng một cài đặt trong danh sách cho phép; trả về mô tả kết quả.</summary>
    string ApplySetting(string key, string value);
    /// <summary>Đặt mức hình riêng cho một máy (0 = giữ nguyên / dùng cài đặt chung) rồi mở lại luồng của máy đó.</summary>
    string SetQuality(string id, int maxSize, int fps, int kbps);
    /// <summary>Chạy thao tác hàng loạt và chờ xong; trả về bảng kết quả từng máy.</summary>
    Task<string> RunBatchAsync(string op, List<string> ids, Dictionary<string, object?> args, CancellationToken ct);
    /// <summary>Địa chỉ ADB đang dùng của một máy (serial USB hoặc ip:port) — null nếu máy không sẵn sàng.</summary>
    string? AdbAddress(string id);
    /// <summary>Chạm (hoặc giữ) tại toạ độ chuẩn hoá 0..1 của màn hình máy. Trả về mô tả đường đã dùng.</summary>
    Task<string> TapAsync(string id, double nx, double ny, int holdMs, CancellationToken ct);
    /// <summary>Vuốt từ điểm này tới điểm kia trong <paramref name="ms"/> mili giây (toạ độ chuẩn hoá 0..1).</summary>
    Task<string> SwipeAsync(string id, double x1, double y1, double x2, double y2, int ms, CancellationToken ct);
    /// <summary>Kích thước màn hình thật (pixel) của máy — 0 nếu không đọc được.</summary>
    Task<(int W, int H)> ScreenSizeAsync(string id, CancellationToken ct);
    /// <summary>Cây giao diện hiện tại (XML của uiautomator) — null nếu máy không trả lời.</summary>
    Task<string?> UiDumpAsync(string id, CancellationToken ct);
    void OpenViewer(string id);
    void OpenSupport();
    void OpenAiSettings();
    void OpenSettings();
    void OpenChatWindow();
    void Refresh();
    void Toast(string message, string kind = "");
}

public sealed record AiToolResult(bool Ok, string Content, string Summary, IReadOnlyList<AiImage>? Images = null);

/// <summary>Sổ đăng ký công cụ: mô tả (JSON Schema) + cách chạy trên các máy đã chọn.</summary>
public sealed class AiToolHost
{
    readonly IAiHost host;

    public AiToolHost(IAiHost host) => this.host = host;

    public IAiHost Host => host;

    sealed record ToolDef(string Name, string Description, string Params, bool Sensitive,
        Func<JsonObject, CancellationToken, Task<AiToolResult>> Run);

    static string Schema(params (string Name, string Type, string Desc, bool Required)[] props)
    {
        var o = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };
        var req = new JsonArray();
        foreach (var (name, type, desc, required) in props)
        {
            var p = new JsonObject { ["type"] = type, ["description"] = desc };
            if (type == "array") p["items"] = new JsonObject { ["type"] = "string" };
            o["properties"]![name] = p;
            if (required) req.Add(name);
        }
        if (req.Count > 0) o["required"] = req;
        return o.ToJsonString();
    }

    static readonly string DeviceArg = "Phones to act on: number (\"3\"), name, or id. Leave empty = the phones selected in ControlPhone. A name must match exactly one phone; ambiguous or unknown names are refused and nothing runs.";
    static readonly string DeviceArgReq = "Target phone: number (\"3\"), name or id — must match exactly one phone.";

    List<ToolDef>? defs;
    List<ToolDef> Defs => defs ??= BuildDefs();

    List<ToolDef> BuildDefs() =>
    [
        new("list_devices", "List every phone ControlPhone knows about, with number, name, model, Android version, status, transport (usb/wifi), battery, groups and whether it is selected.",
            Schema(), false, (a, ct) => Task.FromResult(ListDevices())),

        new("device_details", "Full details of one phone: model, Android/SDK, battery, temperature, IP, transports, groups, root, paused state, current errors.",
            Schema(("device", "string", DeviceArgReq, true)), false, (a, ct) => Task.FromResult(Details(a))),

        new("device_log", "Read the per-phone log of one phone: connection state changes, stream errors and the results of operations run on that phone. Use it to diagnose a phone that keeps failing.",
            Schema(("device", "string", DeviceArgReq, true), ("lines", "number", "How many recent lines (default 40, max 200)", false)),
            false, (a, ct) => Task.FromResult(DeviceLogOf(a))),

        new("list_groups", "List device groups defined by the user.", Schema(), false, (a, ct) => Task.FromResult(Groups())),

        new("assign_group", "Add or remove phones from a named group (creates the group when missing).",
            Schema(("devices", "array", DeviceArg, false), ("group", "string", "Group name", true), ("mode", "string", "add (default) or remove", false)),
            false, (a, ct) => Task.FromResult(AssignGroup(a))),

        new("rename_device", "Give a phone a friendly name (kept across restarts).",
            Schema(("device", "string", DeviceArgReq, true), ("name", "string", "New name (max 40 chars)", true)),
            false, (a, ct) => Task.FromResult(Rename(a))),

        new("select_devices", "Change the ControlPhone selection. mode: replace (default), add, remove, all, none.",
            Schema(("devices", "array", DeviceArg, false), ("mode", "string", "replace|add|remove|all|none", false)),
            false, (a, ct) => Task.FromResult(Select(a))),

        new("stream_control", "Control the live view of phones. action: restart (reconnect the video stream), pause (stop streaming, still controllable), resume, zoom (open the large view of one phone), fit (fit the grid).",
            Schema(("devices", "array", DeviceArg, false), ("action", "string", "restart|pause|resume|zoom|fit", true)),
            false, (a, ct) => Stream(a, ct)),

        new("device_action", "Send a phone key/gesture: back, home, recents, power, volumeup, volumedown, unlock, screenoff, screenon, notif (pull notification bar), rotate.",
            Schema(("devices", "array", DeviceArg, false), ("action", "string", "back|home|recents|power|volumeup|volumedown|unlock|screenoff|screenon|notif|rotate", true)),
            true, (a, ct) => RunBatch("device_action", a, "action", "device action", ct)),

        new("send_text", "Type text into the currently focused field of the phones. Plain ASCII works over adb; any other " +
            "language (Arabic, Vietnamese, Chinese…) needs an open mirror session on that phone, otherwise the tool reports " +
            "which phones could not receive it.",
            Schema(("devices", "array", DeviceArg, false), ("text", "string", "Text to type", true)),
            true, (a, ct) => SendText(a, ct)),

        new("open_url", "Open a web link on the phones.",
            Schema(("devices", "array", DeviceArg, false), ("url", "string", "http(s) URL", true)),
            true, (a, ct) => RunBatch("open_url", a, "url", "open URL", ct)),

        new("app_control", "Manage apps on the phones. op: launch, stop, clear (clear app data), uninstall.",
            Schema(("devices", "array", DeviceArg, false), ("op", "string", "launch|stop|clear|uninstall", true), ("package", "string", "Package name, e.g. com.android.chrome", true)),
            true, (a, ct) => AppControl(a, ct)),

        new("install_apk", "Install an APK file that exists on the PC, on the phones.",
            Schema(("devices", "array", DeviceArg, false), ("path", "string", "Full path of the .apk on this PC", true)),
            true, (a, ct) => InstallApk(a, ct)),

        new("push_file", "Copy a file from the PC to the phones.",
            Schema(("devices", "array", DeviceArg, false), ("path", "string", "Full path on this PC", true), ("dir", "string", "Target folder on the phone (default /sdcard/Download/)", false)),
            true, (a, ct) => PushFile(a, ct)),

        new("shell", "Run an ADB shell command on the phones and return each phone's output. root=true runs it through su.",
            Schema(("devices", "array", DeviceArg, false), ("command", "string", "Shell command", true), ("root", "boolean", "Run as root (su -c)", false)),
            true, (a, ct) => Shell(a, ct)),

        new("connect_device", "Connect a phone over Wi-Fi/network by address (\"192.168.1.50\" or \"ip:port\").",
            Schema(("address", "string", "IP or IP:port", true)), false, (a, ct) => Connect(a, ct)),

        new("scan_lan", "Scan the PC's local networks for phones with ADB over network and connect them.",
            Schema(("port", "integer", "ADB TCP port to look for (default 5555)", false)), false, (a, ct) => Scan(a, ct)),

        new("screenshot", "Take a full-resolution screenshot of the phones and save it on the PC.",
            Schema(("devices", "array", DeviceArg, false)), false, (a, ct) => RunBatch("screenshot", a, null, "screenshot", ct)),

        new("get_settings", "Read the current ControlPhone settings (video quality, connection, performance).", Schema(), false,
            (a, ct) => Task.FromResult(new AiToolResult(true, host.SettingsSnapshot(), "read settings"))),

        new("set_setting", "Change one setting. Allowed keys: thumbMaxSize, thumbBitRateKbps, thumbFps, hqMaxSize, hqBitRateKbps, hqFps, preferTransport(usb|wifi), autoReconnectWifi, screenOffOnConnect, powerOnConnect, focusViewer, lanAuto, lanPorts, maxParallelStart, maxParallelJobs, killAdbOnExit, softwareEncoder, theme(dark|light), language(vi|en|ar|zh-CN|zh-TW|de|fr).",
            Schema(("key", "string", "Setting name", true), ("value", "string", "New value", true)),
            true, (a, ct) => Task.FromResult(SetSetting(a))),

        new("diagnostics", "Connection diagnostics: ADB state of every phone, duplicate serials, tile count.", Schema(), false,
            (a, ct) => Task.FromResult(new AiToolResult(true, host.Diagnostics(), "read diagnostics"))),

        new("read_logs", "Read the most recent ControlPhone operation log lines (batch operations, connection events, errors).",
            Schema(("lines", "integer", "How many lines (default 80, max 400)", false)), false, (a, ct) => Task.FromResult(ReadLogs(a))),

        new("app_guide", "Explain how ControlPhone works: topics devices, groups, sync, wifi, streaming, performance, ai, support, troubleshooting.",
            Schema(("topic", "string", "Topic name (optional)", false)), false, (a, ct) => Task.FromResult(Guide(a))),

        new("get_stream_stats", "Live performance of every phone's grid stream: frames per second, kbps, decode time, dropped frames and the quality level in use. Use it before blaming the network or the phone.",
            Schema(("device", "string", "Number or name of one phone (optional; omit for all)", false)), false,
            (a, ct) => Task.FromResult(StreamStats(a))),

        new("diagnose_device", "Read one phone's log and return the root cause plus the fix (ADB key, USB/Wi-Fi drop, encoder, key frame, adb port conflict). Read-only.",
            Schema(("device", "string", "Number or name of the phone", true)), false,
            (a, ct) => Task.FromResult(Diagnose(a))),

        new("set_stream_quality", "Set this phone's grid quality (resolution / fps / kbps). 0 keeps the current value. The stream of that phone restarts; other phones are not touched.",
            Schema(("device", "string", "Number or name of the phone", true),
                   ("maxSize", "integer", "Max resolution in px (e.g. 480, 720, 1080; 0 = keep)", false),
                   ("fps", "integer", "Frames per second (1-60; 0 = keep)", false),
                   ("kbps", "integer", "Video bitrate in kbps (30-20000; 0 = keep)", false)), true,
            (a, ct) => Task.FromResult(SetQuality(a))),

        new("look", "Take a screenshot of one or more phones, downscale it and actually LOOK at it with a vision model: read the UI, find buttons and text, then decide the next tap. Use it whenever the user describes something on screen or a step failed and you need to see why.",
            Schema(("devices", "array", DeviceArg, false), ("question", "string", "What to check on the screen (optional)", false)), true,
            (a, ct) => Look(a, ct)),

        new("tap", "Tap what you SEE. Coordinates are pixels in the screenshot you last got from look for that phone — not the phone's own resolution, not 0..1. Call look first, read the target's position in that image, then tap. Add toX/toY to swipe instead, and hold (ms) to long-press.",
            Schema(("device", "string", DeviceArgReq, true),
                   ("x", "number", "X in the last screenshot of this phone", true),
                   ("y", "number", "Y in the last screenshot of this phone", true),
                   ("hold", "integer", "Long-press duration in ms (default 60, max 5000)", false),
                   ("toX", "number", "Swipe end X (same screenshot space)", false),
                   ("toY", "number", "Swipe end Y (same screenshot space)", false),
                   ("ms", "integer", "Swipe duration in ms (default 300, max 5000)", false)), true,
            (a, ct) => Tap(a, ct)),

        new("screen_text", "Read the screen as TEXT instead of pixels: every visible label, button and field with its centre in screen pixels. Cheaper and more exact than look, works with text-only models, and immune to language/DPI guessing. Use it before tap_text, or instead of look when you only need words.",
            Schema(("device", "string", DeviceArgReq, true), ("max", "integer", "Maximum elements to list (default 60, max 200)", false)), true,
            (a, ct) => ScreenText(a, ct)),

        new("tap_text", "Tap the control whose label is exactly this text (or the closest partial match). No coordinates: the app reads the real UI tree and taps the element's centre. If several controls match, it refuses and lists them — then use tap with a look.",
            Schema(("device", "string", DeviceArgReq, true), ("text", "string", "Label on the button/field, e.g. OK, Settings, تسجيل الدخول", true),
                   ("id", "string", "Resource id instead of text, e.g. com.android.settings:id/search", false),
                   ("index", "integer", "Which match to use when several exist (1 = first)", false)), true,
            (a, ct) => TapText(a, ct)),

        new("read_ai_audit", "Read the audit log of what the AI actually executed: tool name, phone targets, duration, result. Read-only.",
            Schema(("lines", "integer", "How many entries (default 30, max 200)", false)), false, (a, ct) =>
            {
                var n = Math.Clamp(I(a, "lines", 30), 1, 200);
                var entries = AiAudit.Tail(n);
                return Task.FromResult(new AiToolResult(true, AiAudit.Format(entries), $"{entries.Count} audit entries"));
            }),

        new("open_support", "Open the 'Our links & support' section (email, Telegram channel and group, Facebook page, Sham Cash ID).", Schema(), false,
            (a, ct) => { host.OpenSupport(); return Task.FromResult(new AiToolResult(true, "Opened the support section.", "opened support")); }),

        new("open_ai_settings", "Open the AI provider settings so the user can add or change an API key.", Schema(), false,
            (a, ct) => { host.OpenAiSettings(); return Task.FromResult(new AiToolResult(true, "Opened AI provider settings.", "opened AI settings")); }),
    ];

    public IReadOnlyList<AiToolSpec> Specs => Defs.Select(d => new AiToolSpec(d.Name, d.Description, d.Params, d.Sensitive)).ToList();

    public bool IsSensitive(string name) => Defs.FirstOrDefault(d => d.Name == name)?.Sensitive == true;

    public async Task<AiToolResult> ExecuteAsync(string name, string argumentsJson, CancellationToken ct)
    {
        var def = Defs.FirstOrDefault(d => d.Name == name);
        if (def == null) return new AiToolResult(false, $"Unknown tool: {name}", "unknown tool");
        JsonObject args;
        try { args = JsonNode.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson) as JsonObject ?? new JsonObject(); }
        catch { return new AiToolResult(false, "Arguments are not valid JSON.", "bad arguments"); }
        try { return await def.Run(args, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return new AiToolResult(false, "Stopped by the user.", "stopped"); }
        catch (Exception e) { return new AiToolResult(false, e.Message, "error: " + e.Message); }
    }

    // ---------------- nhìn màn hình ----------------
    /// <summary>Kích thước ảnh gần nhất mà mô hình đã thấy của từng máy, để đổi pixel-trong-ảnh thành toạ độ màn hình.</summary>
    readonly Dictionary<string, (int ImgW, int ImgH)> lastShot = [];

    /// <summary>Ghi nhận ảnh vừa gửi cho mô hình (gọi từ <see cref="Look"/>; kiểm thử gọi trực tiếp).</summary>
    internal void RememberShot(string deviceId, int imgW, int imgH)
    {
        if (imgW > 0 && imgH > 0) lastShot[deviceId] = (imgW, imgH);
    }

    /// <summary>
    /// Chụp màn hình thật qua ADB rồi trả ảnh về cho mô hình. Ảnh chỉ đi tới nhà cung cấp mà người dùng đã cấu hình, và công
    /// cụ này là "nhạy cảm" nên mặc định phải có sự đồng ý — nội dung màn hình điện thoại là dữ liệu riêng tư.
    /// </summary>
    async Task<AiToolResult> Look(JsonObject a, CancellationToken ct)
    {
        var targets = Targets(a);
        if (targets.Count == 0) return new AiToolResult(false, NoTargets(), "no target");
        if (targets.Count > AiVision.MaxImagesPerTurn)
            return new AiToolResult(false,
                $"Too many phones in one look ({targets.Count}). Ask for at most {AiVision.MaxImagesPerTurn} at a time — one image per phone.",
                "too many phones");

        var images = new List<AiImage>();
        var lines = new List<string>();
        foreach (var t in targets)
        {
            ct.ThrowIfCancellationRequested();
            var addr = host.AdbAddress(t.Id);
            if (addr == null) { lines.Add($"#{t.Num} {t.Name}: not ready (no ADB address) — nothing captured"); continue; }
            try
            {
                var img = await AiVision.CaptureAsync(addr, AiVision.MaxWidth, ct).ConfigureAwait(false);
                if (img == null) { lines.Add($"#{t.Num} {t.Name}: screencap returned no valid PNG"); continue; }
                images.Add(img);
                RememberShot(t.Id, img.Width, img.Height);
                lines.Add($"#{t.Num} {t.Name}: {AiVision.Describe(img)}");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { lines.Add($"#{t.Num} {t.Name}: capture failed — {e.Message}"); }
        }

        if (images.Count == 0)
            return new AiToolResult(false, "No screenshot could be captured:\n" + string.Join("\n", lines), "capture failed");

        var question = S(a, "question");
        var caption = "Screenshot from ControlPhone" + (question != "" ? $" — question: {question}" : "") +
                      ". Read the screen: what app is open, what is visible, which buttons and labels you can see.";
        return new AiToolResult(true,
            $"Captured {images.Count} screen(s):\n" + string.Join("\n", lines) + "\n\n" + caption,
            $"looked at {images.Count} phone screen(s)", images);
    }

    /// <summary>
    /// Chạm đúng chỗ mô hình đã nhìn thấy. Toạ độ mô hình đưa là pixel trong ảnh chụp trước đó, nên phải đổi sang tỉ lệ
    /// 0..1 của màn hình máy — làm sai bước này là chạm vào chỗ khác hoàn toàn, trên máy thật.
    /// </summary>
    async Task<AiToolResult> Tap(JsonObject a, CancellationToken ct)
    {
        var (hit, problem) = MatchOne(AllTargets(), S(a, "device"));
        if (hit == null) return new AiToolResult(false, problem, "no target");
        if (!lastShot.TryGetValue(hit.Id, out var shot))
            return new AiToolResult(false,
                $"I have no screenshot of #{hit.Num} yet, so pixel coordinates would be a guess. Call look on #{hit.Num} first, then give the position you see in that image.",
                "no screenshot yet");

        var x = D(a, "x");
        var y = D(a, "y");
        if (!AiVision.TryNormalize(x, y, shot.ImgW, shot.ImgH, out var nx, out var ny))
            return new AiToolResult(false,
                $"({x:0}, {y:0}) is outside the last screenshot of #{hit.Num}, which was {shot.ImgW}×{shot.ImgH} px. Give a position inside that image.",
                "coordinates outside the screenshot");

        var hold = Math.Clamp(I(a, "hold", 60), 0, 5000);
        var hasTo = a.ContainsKey("toX") && a.ContainsKey("toY");
        if (hasTo)
        {
            var tx = D(a, "toX");
            var ty = D(a, "toY");
            if (!AiVision.TryNormalize(tx, ty, shot.ImgW, shot.ImgH, out var ntx, out var nty))
                return new AiToolResult(false, $"The swipe end ({tx:0}, {ty:0}) is outside the last screenshot of #{hit.Num}.", "swipe end outside the screenshot");
            var ms = Math.Clamp(I(a, "ms", 300), 50, 5000);
            var how = await host.SwipeAsync(hit.Id, nx, ny, ntx, nty, ms, ct).ConfigureAwait(false);
            return new AiToolResult(true,
                $"Swiped #{hit.Num} {hit.Name} from ({x:0}, {y:0}) to ({tx:0}, {ty:0}) in the {shot.ImgW}×{shot.ImgH} screenshot ({ms} ms, {how}). Call look again to check the result.",
                $"swiped #{hit.Num} ({ms} ms)");
        }

        var mode = await host.TapAsync(hit.Id, nx, ny, hold, ct).ConfigureAwait(false);
        return new AiToolResult(true,
            $"Tapped #{hit.Num} {hit.Name} at ({x:0}, {y:0}) in the {shot.ImgW}×{shot.ImgH} screenshot = {ny * 100:0.0} % down the screen ({mode}). Call look again to verify what changed.",
            $"tapped #{hit.Num} at ({x:0},{y:0})");
    }

    // ---------------- đọc màn hình bằng chữ, bấm theo tên ----------------
    /// <summary>
    /// Đọc cây giao diện: chính xác hơn ảnh, rẻ hơn ảnh, và là con đường duy nhất cho mô hình không có thị giác.
    /// </summary>
    async Task<AiToolResult> ScreenText(JsonObject a, CancellationToken ct)
    {
        var (hit, problem) = MatchOne(AllTargets(), S(a, "device"));
        if (hit == null) return new AiToolResult(false, problem, "no target");
        var xml = await host.UiDumpAsync(hit.Id, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(xml))
            return new AiToolResult(false,
                $"#{hit.Num} did not return a UI dump. The screen may be off, or the phone is busy — turn it on and try again, or use look for a screenshot.",
                "no UI dump");
        var nodes = AiUiTree.Parse(xml);
        if (nodes.Count == 0)
            return new AiToolResult(false, $"#{hit.Num} returned a UI dump with no readable elements (it may be a game or a video surface). Use look instead.",
                "empty UI dump");
        var max = Math.Clamp(I(a, "max", 60), 5, 200);
        return new AiToolResult(true,
            $"#{hit.Num} {hit.Name} — {nodes.Count} elements visible (★ = tapable):\n" + AiUiTree.Compact(nodes, max),
            $"read {nodes.Count} elements on #{hit.Num}");
    }

    /// <summary>
    /// Bấm theo tên nút: đọc cây giao diện, tìm phần tử, bấm tâm của nó. Nhiều kết quả trùng tên thì từ chối và liệt kê —
    /// bấm nhầm nút "OK" thứ hai trên một hộp thoại xoá dữ liệu là lỗi không thể sửa.
    /// </summary>
    async Task<AiToolResult> TapText(JsonObject a, CancellationToken ct)
    {
        var (hit, problem) = MatchOne(AllTargets(), S(a, "device"));
        if (hit == null) return new AiToolResult(false, problem, "no target");
        var text = S(a, "text");
        var id = S(a, "id");
        if (text.Length == 0 && id.Length == 0)
            return new AiToolResult(false, "Give either text or id.", "missing text");

        var xml = await host.UiDumpAsync(hit.Id, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(xml))
            return new AiToolResult(false, $"#{hit.Num} did not return a UI dump — the screen may be off. Use screen_text to check.", "no UI dump");
        var nodes = AiUiTree.Parse(xml);
        var matches = text.Length > 0 ? AiUiTree.Find(nodes, text) : AiUiTree.FindById(nodes, id);
        if (matches.Count == 0)
            return new AiToolResult(false,
                $"No control labelled \"{text}{id}\" on #{hit.Num}. Call screen_text on it to see the exact labels currently on screen.",
                "label not found");

        var index = I(a, "index", 1);
        if (matches.Count > 1 && index <= 0)
            return new AiToolResult(false,
                $"{matches.Count} controls match \"{text}\":\n" + string.Join("\n", matches.Select(m => $"  {m.Label} · {m.CenterX},{m.CenterY}")) +
                "\nPick one with index=1..N, or use look and tap with a coordinate.",
                $"{matches.Count} matches — needs a choice");
        var chosen = matches[Math.Clamp(index, 1, matches.Count) - 1];

        var (w, h) = await host.ScreenSizeAsync(hit.Id, ct).ConfigureAwait(false);
        if (!AiUiTree.TryCenter(chosen, w, h, out var nx, out var ny))
            return new AiToolResult(false, $"Could not read the screen size of #{hit.Num}, so the centre of \"{chosen.Label}\" cannot be computed.", "no screen size");

        var mode = await host.TapAsync(hit.Id, nx, ny, 60, ct).ConfigureAwait(false);
        var extra = matches.Count > 1 ? $" (chose {Math.Clamp(index, 1, matches.Count)} of {matches.Count} matches)" : "";
        return new AiToolResult(true,
            $"Tapped \"{chosen.Label}\" on #{hit.Num} {hit.Name} at {chosen.CenterX},{chosen.CenterY} of {w}×{h}{extra} ({mode}). Run screen_text again to confirm it changed.",
            $"tapped \"{chosen.Label}\" on #{hit.Num}");
    }

    // ---------------- hiệu năng & chẩn đoán ----------------
    AiToolResult StreamStats(JsonObject a)
    {
        var devs = host.Devices().ToList();
        var single = S(a, "device");
        if (single != "")
        {
            var (hit, problem) = MatchOne(devs.Select(d => new PhoneTarget(d.Id, d.Num, d.Name, d.Status)).ToList(), single);
            if (hit == null) return new AiToolResult(false, problem, "device not found");
            devs = devs.Where(d => d.Id == hit.Id).ToList();
        }
        if (devs.Count == 0) return new AiToolResult(false, "No phones are connected.", "no devices");
        var sb = new StringBuilder();
        foreach (var d in devs)
        {
            sb.Append($"#{d.Num} {d.Name} ({d.Status}, {d.Transport}) — ");
            if (d.AgeMs > 3000) sb.Append($"stalled: no frame for {d.AgeMs / 1000:0.0}s");
            else sb.Append(d.Fps > 0 ? $"{d.Fps:0} fps · {d.Kbps:N0} kbps · {d.DecodeMs:0.0} ms/frame" : "no video yet");
            if (d.Dropped > 0) sb.Append($" · {d.Dropped} dropped");
            if (d.Skipped > 0) sb.Append($" · {d.Skipped} skipped (waiting for a key frame)");
            if (d.Plan != "") sb.Append($" · plan {d.Plan}");
            sb.AppendLine();
        }
        return new AiToolResult(true, sb.ToString().TrimEnd(), $"{devs.Count} phone(s)");
    }

    AiToolResult Diagnose(JsonObject a)
    {
        var devs = host.Devices().ToList();
        var (hit, problem) = MatchOne(devs.Select(d => new PhoneTarget(d.Id, d.Num, d.Name, d.Status)).ToList(), S(a, "device"));
        if (hit == null) return new AiToolResult(false, problem, "device not found");
        var diag = Diagnostics.ForDevice(hit.Id);
        var info = devs.FirstOrDefault(d => d.Id == hit.Id);
        if (diag == null)
            return new AiToolResult(true, $"#{hit.Num} {hit.Name}: nothing in the log matches a known failure. Status: {hit.Status}." +
                (string.IsNullOrEmpty(info?.Error) ? "" : $" Last error: {info!.Error}"), "no known failure");
        var text = $"#{hit.Num} {hit.Name}: {diag.Severity.ToUpperInvariant()} · {diag.Code} (seen {diag.Hits}x)\n" +
                   $"Cause: {diag.Cause}\nFix: {diag.Fix}" + (diag.AutoFixable ? "\nControlPhone can handle this automatically." : "");
        return new AiToolResult(true, text, diag.Code);
    }

    AiToolResult SetQuality(JsonObject a)
    {
        var devs = host.Devices().ToList();
        var (hit, problem) = MatchOne(devs.Select(d => new PhoneTarget(d.Id, d.Num, d.Name, d.Status)).ToList(), S(a, "device"));
        if (hit == null) return new AiToolResult(false, problem, "device not found");
        var size = Math.Clamp(I(a, "maxSize", 0), 0, 2560);
        var fps = Math.Clamp(I(a, "fps", 0), 0, 60);
        var kbps = Math.Clamp(I(a, "kbps", 0), 0, 20_000);
        if (size == 0 && fps == 0 && kbps == 0)
            return new AiToolResult(false, "Nothing to change: give maxSize, fps or kbps.", "no values");
        return new AiToolResult(true, host.SetQuality(hit.Id, size, fps, kbps), $"#{hit.Num} quality");
    }

    // ---------------- tiện ích tham số ----------------
    static string S(JsonObject a, string k, string def = "") =>
        a[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : a[k] is JsonValue n && n.GetValueKind() == System.Text.Json.JsonValueKind.Number ? a[k]!.ToString() : def;

    static bool B(JsonObject a, string k) => a[k] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    static double D(JsonObject a, string k)
    {
        if (a[k] is not JsonValue v) return double.NaN;
        if (v.TryGetValue<double>(out var d)) return d;
        return double.TryParse(v.ToString(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var p) ? p : double.NaN;
    }

    static int I(JsonObject a, string k, int def)
    {
        if (a[k] is not JsonValue v) return def;
        if (v.TryGetValue<int>(out var i)) return i;
        return int.TryParse(v.ToString(), out var p) ? p : def;
    }

    static List<string> Arr(JsonObject a, string k) =>
        a[k] is JsonArray arr ? arr.Select(x => x?.ToString() ?? "").Where(s => s.Trim() != "").ToList() : [];

    List<PhoneTarget> Targets(JsonObject a)
    {
        var tokens = Arr(a, "devices");
        var single = S(a, "device");
        if (single != "") tokens.Insert(0, single);
        var all = B(a, "all");
        return Resolve(tokens, all);
    }

    internal sealed record PhoneTarget(string Id, int Num, string Name, string Status);

    List<PhoneTarget> AllTargets() => host.Devices()
        .Select(d => new PhoneTarget(d.Id, d.Num, d.Name, d.Status)).ToList();

    /// <summary>
    /// Ghép đúng MỘT mục trong "devices" với đúng MỘT máy. Trước 3.20 hàm này lấy máy đầu tiên khớp một phần tên, nên
    /// "Pixel" trên máy có "Pixel 8" và "Pixel 8 Pro" chọn ngầm một máy, và một mục gõ sai thì bị bỏ qua im lặng — công cụ
    /// nhạy cảm (xoá dữ liệu, gỡ ứng dụng, shell) chạy trên máy người dùng không hề chỉ định. Giờ: mơ hồ = từ chối.
    /// </summary>
    internal static (PhoneTarget? Hit, string Problem) MatchOne(IReadOnlyList<PhoneTarget> devices, string raw)
    {
        var token = (raw ?? "").Trim();
        if (token == "") return (null, "empty entry");
        var bare = token.TrimStart('#');
        var byId = devices.Where(d => d.Id == token || d.Id == bare).ToList();
        if (byId.Count == 1) return (byId[0], "");
        if (int.TryParse(bare, out var num))
        {
            var byNum = devices.Where(d => d.Num == num).ToList();
            if (byNum.Count == 1) return (byNum[0], "");
            return byNum.Count > 1
                ? (null, $"number {num} is used by {byNum.Count} phones")
                : (null, $"no phone has the number {num}");
        }
        var exact = devices.Where(d => string.Equals(d.Name, token, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count == 1) return (exact[0], "");
        if (exact.Count > 1) return (null, $"{exact.Count} phones are called \"{token}\"");
        var part = devices.Where(d => d.Name.Contains(token, StringComparison.OrdinalIgnoreCase)).ToList();
        return part.Count switch
        {
            1 => (part[0], ""),
            0 => (null, $"nothing matches \"{token}\""),
            _ => (null, $"\"{token}\" matches {part.Count} phones ({string.Join(", ", part.Select(p => "#" + p.Num))})"),
        };
    }

    /// <summary>Danh sách máy đích; ném lỗi (không chạy gì) nếu có mục không xác định được duy nhất.</summary>
    List<PhoneTarget> Resolve(List<string> tokens, bool all)
    {
        var devices = AllTargets();
        if (all) return devices;
        if (tokens.Count == 0)
        {
            var sel = host.SelectedIds();
            return devices.Where(d => sel.Contains(d.Id)).ToList();
        }
        var res = new List<PhoneTarget>();
        var problems = new List<string>();
        foreach (var raw in tokens)
        {
            var (hit, why) = MatchOne(devices, raw);
            if (hit == null) { problems.Add($"{raw.Trim()}: {why}"); continue; }
            if (!res.Contains(hit)) res.Add(hit);
        }
        if (problems.Count > 0)
            throw new InvalidOperationException("Nothing was run — these entries do not name one phone: "
                + string.Join("; ", problems) + ". Known phones: "
                + string.Join(", ", devices.OrderBy(d => d.Num).Select(d => $"#{d.Num} {d.Name}")));
        return res;
    }

    static string NoTargets() =>
        "No phones targeted. Select phones in ControlPhone first, or pass their numbers/names in \"devices\", or set \"all\": true to target every phone.";

    static string Ids(IEnumerable<PhoneTarget> t) => string.Join(", ", t.Select(x => $"#{x.Num} {x.Name}"));

    // ---------------- công cụ đọc ----------------
    AiToolResult ListDevices()
    {
        var devs = host.Devices();
        if (devs.Count == 0) return new AiToolResult(true, "No phones are known yet. Connect a phone by USB or add it over Wi-Fi.", "0 phones");
        var sel = host.SelectedIds();
        var sb = new StringBuilder();
        sb.AppendLine($"{devs.Count} phone(s) known · {devs.Count(d => d.Status == "online")} online · selected: {(sel.Count == 0 ? "none" : string.Join(", ", devs.Where(d => sel.Contains(d.Id)).Select(d => "#" + d.Num)))}");
        foreach (var d in devs.OrderBy(d => d.Num))
        {
            var flags = new List<string>();
            if (sel.Contains(d.Id)) flags.Add("selected");
            if (d.Paused) flags.Add("paused");
            if (d.Root) flags.Add("root");
            if (d.Streaming) flags.Add("streaming");
            sb.AppendLine($"#{d.Num} · {d.Name} · {d.Model} · Android {d.Android} · {d.Status} · {d.Transport} · battery {(d.Battery?.ToString() ?? "?")}%{(d.Charging == true ? " charging" : "")} · groups: {(d.Groups.Count == 0 ? "-" : string.Join("/", d.Groups))}{(flags.Count > 0 ? " · " + string.Join(", ", flags) : "")}{(string.IsNullOrEmpty(d.Error) ? "" : " · error: " + d.Error)}");
        }
        return new AiToolResult(true, sb.ToString().TrimEnd(), $"{devs.Count} phones listed");
    }

    AiToolResult Details(JsonObject a)
    {
        var t = Targets(a);
        if (t.Count == 0) return new AiToolResult(false, NoTargets(), "no target");
        return new AiToolResult(true, string.Join("\n\n", t.Select(x => host.DeviceDetails(x.Id))), "details of " + Ids(t));
    }

    AiToolResult DeviceLogOf(JsonObject a)
    {
        var t = Targets(a);
        if (t.Count == 0) return new AiToolResult(false, NoTargets(), "no target");
        var lines = a["lines"] is JsonNode n && int.TryParse(n.ToString(), out var l) ? Math.Clamp(l, 1, 200) : 40;
        var sb = new StringBuilder();
        foreach (var d in t)
        {
            var text = DeviceLog.Format(d.Id, lines);
            sb.AppendLine($"#{d.Num} · {d.Name} — {(text == "" ? "no entries yet" : "last " + lines + " lines:")}");
            if (text != "") sb.AppendLine(text);
            sb.AppendLine();
        }
        return new AiToolResult(true, sb.ToString().TrimEnd(), "log of " + Ids(t));
    }

    AiToolResult Groups()
    {
        var groups = Store.State.Groups;
        if (groups.Count == 0) return new AiToolResult(true, "No groups yet.", "0 groups");
        var sb = new StringBuilder();
        foreach (var g in groups)
        {
            var members = host.Devices().Where(d => d.Groups.Contains(g)).OrderBy(d => d.Num).Select(d => "#" + d.Num).ToList();
            sb.AppendLine($"{g}: {(members.Count == 0 ? "(empty)" : string.Join(", ", members))}");
        }
        return new AiToolResult(true, sb.ToString().TrimEnd(), $"{groups.Count} groups");
    }

    // ---------------- công cụ thay đổi ----------------
    AiToolResult AssignGroup(JsonObject a)
    {
        var group = S(a, "group").Trim();
        if (group == "") return new AiToolResult(false, "Missing group name.", "missing group");
        var t = Targets(a);
        if (t.Count == 0) return new AiToolResult(false, NoTargets(), "no target");
        var remove = S(a, "mode", "add").Equals("remove", StringComparison.OrdinalIgnoreCase);
        foreach (var x in t)
        {
            var meta = Store.Meta(x.Id);
            meta.Groups.RemoveAll(g => g.Equals(group, StringComparison.OrdinalIgnoreCase));
            if (!remove) meta.Groups.Add(group);
        }
        if (!remove && !Store.State.Groups.Contains(group, StringComparer.OrdinalIgnoreCase)) Store.State.Groups.Add(group);
        Store.Save();
        host.Refresh();
        return new AiToolResult(true, $"{(remove ? "Removed" : "Added")} {Ids(t)} {(remove ? "from" : "to")} group \"{group}\".", $"group {group} updated");
    }

    AiToolResult Rename(JsonObject a)
    {
        var t = Targets(a);
        if (t.Count != 1) return new AiToolResult(false, "Rename needs exactly one phone.", "need one phone");
        var name = S(a, "name").Trim();
        if (name == "") return new AiToolResult(false, "Missing new name.", "missing name");
        if (name.Length > 40) name = name[..40];
        Store.Meta(t[0].Id).Label = name;
        Store.Save();
        host.Refresh();
        return new AiToolResult(true, $"#{t[0].Num} is now called \"{name}\".", "renamed");
    }

    AiToolResult Select(JsonObject a)
    {
        var mode = S(a, "mode", "replace").ToLowerInvariant();
        var all = AllTargets();
        var sel = host.SelectedIds().ToList();
        switch (mode)
        {
            case "all": host.SetSelection(all.Select(x => x.Id)); return new AiToolResult(true, $"Selected all {all.Count} phones.", "selected all");
            case "none": host.SetSelection([]); return new AiToolResult(true, "Cleared the selection.", "selection cleared");
        }
        var t = Targets(a);
        if (t.Count == 0) return new AiToolResult(false, NoTargets(), "no target");
        var next = mode switch
        {
            "add" => sel.Concat(t.Select(x => x.Id)).Distinct().ToList(),
            "remove" => sel.Where(id => t.All(x => x.Id != id)).ToList(),
            _ => t.Select(x => x.Id).ToList(),
        };
        host.SetSelection(next);
        return new AiToolResult(true, $"Selection is now {next.Count} phone(s): {Ids(t)}.", "selection updated");
    }

    async Task<AiToolResult> Stream(JsonObject a, CancellationToken ct)
    {
        var action = S(a, "action").ToLowerInvariant();
        if (action == "fit") { host.Refresh(); return new AiToolResult(true, "Grid fitted to the window.", "fitted grid"); }
        var t = Targets(a);
        if (t.Count == 0) return new AiToolResult(false, NoTargets(), "no target");
        if (action == "zoom")
        {
            if (t.Count != 1) return new AiToolResult(false, "zoom needs exactly one phone.", "need one phone");
            host.OpenViewer(t[0].Id);
            return new AiToolResult(true, $"Opened the large view of #{t[0].Num} {t[0].Name}.", "opened viewer");
        }
        var op = action switch { "pause" => "pause", "resume" => "resume", _ => "restart" };
        return await RunBatch("stream", a, null, op, ct).ConfigureAwait(false);
    }

    // ---------------- công cụ chạy hàng loạt ----------------
    async Task<AiToolResult> RunBatch(string kind, JsonObject a, string? argName, string label, CancellationToken ct)
    {
        var t = Targets(a);
        if (t.Count == 0) return new AiToolResult(false, NoTargets(), "no target");
        string op;
        var p = new Dictionary<string, object?>();
        switch (kind)
        {
            case "device_action":
                op = "action";
                var act = S(a, "action").ToLowerInvariant();
                var allowed = new[] { "back", "home", "recents", "power", "volumeup", "volumedown", "unlock", "screenoff", "screenon", "notif", "rotate" };
                if (!allowed.Contains(act)) return new AiToolResult(false, "Unknown action. Allowed: " + string.Join(", ", allowed), "bad action");
                p["action"] = act;
                label = "action " + act;
                break;
            case "open_url":
                op = "url";
                var url = S(a, "url").Trim();
                if (url == "") return new AiToolResult(false, "Missing url.", "missing url");
                if (!url.Contains("://")) url = "https://" + url;
                p["url"] = url;
                break;
            default:
                op = kind;
                break;
        }
        var text = await host.RunBatchAsync(op, t.Select(x => x.Id).ToList(), p, ct).ConfigureAwait(false);
        var ok = !text.Contains("FAIL") && !text.Contains("failed");
        return new AiToolResult(ok, text, $"{label} on {Ids(t)}");
    }

    async Task<AiToolResult> SendText(JsonObject a, CancellationToken ct)
    {
        var text = S(a, "text");
        if (text == "") return new AiToolResult(false, "Missing text.", "missing text");
        var t = Targets(a);
        if (t.Count == 0) return new AiToolResult(false, NoTargets(), "no target");
        var p = new Dictionary<string, object?> { ["text"] = text };
        var res = await host.RunBatchAsync("text", t.Select(x => x.Id).ToList(), p, ct).ConfigureAwait(false);
        var ok = res.StartsWith("OK");
        return new AiToolResult(ok, res, $"typed text on {Ids(t)}");
    }

    async Task<AiToolResult> AppControl(JsonObject a, CancellationToken ct)
    {
        var opName = S(a, "op").ToLowerInvariant();
        var pkg = S(a, "package").Trim();
        if (pkg == "") return new AiToolResult(false, "Missing package name.", "missing package");
        var op = opName switch { "launch" => "launch", "stop" => "stopapp", "clear" => "clearapp", "uninstall" => "uninstall", _ => "" };
        if (op == "") return new AiToolResult(false, "op must be launch, stop, clear or uninstall.", "bad op");
        var t = Targets(a);
        if (t.Count == 0) return new AiToolResult(false, NoTargets(), "no target");
        var res = await host.RunBatchAsync(op, t.Select(x => x.Id).ToList(), new() { ["pkg"] = pkg }, ct).ConfigureAwait(false);
        return new AiToolResult(true, res, $"{opName} {pkg} on {Ids(t)}");
    }

    async Task<AiToolResult> InstallApk(JsonObject a, CancellationToken ct)
    {
        var path = S(a, "path").Trim().Trim('"');
        if (!File.Exists(path)) return new AiToolResult(false, "File not found on this PC: " + path, "file not found");
        var t = Targets(a);
        if (t.Count == 0) return new AiToolResult(false, NoTargets(), "no target");
        var res = await host.RunBatchAsync("install", t.Select(x => x.Id).ToList(), new() { ["file"] = path }, ct).ConfigureAwait(false);
        return new AiToolResult(true, res, $"installed {Path.GetFileName(path)} on {Ids(t)}");
    }

    async Task<AiToolResult> PushFile(JsonObject a, CancellationToken ct)
    {
        var path = S(a, "path").Trim().Trim('"');
        if (!File.Exists(path)) return new AiToolResult(false, "File not found on this PC: " + path, "file not found");
        var dir = S(a, "dir", "/sdcard/Download/").Trim();
        if (dir == "") dir = "/sdcard/Download/";
        var t = Targets(a);
        if (t.Count == 0) return new AiToolResult(false, NoTargets(), "no target");
        var res = await host.RunBatchAsync("push", t.Select(x => x.Id).ToList(),
            new() { ["file"] = path, ["dir"] = dir, ["name"] = Path.GetFileName(path) }, ct).ConfigureAwait(false);
        return new AiToolResult(true, res, $"copied {Path.GetFileName(path)} to {Ids(t)}");
    }

    async Task<AiToolResult> Shell(JsonObject a, CancellationToken ct)
    {
        var cmd = S(a, "command").Trim();
        if (cmd == "") return new AiToolResult(false, "Missing command.", "missing command");
        var t = Targets(a);
        if (t.Count == 0) return new AiToolResult(false, NoTargets(), "no target");
        var res = await host.RunBatchAsync("shell", t.Select(x => x.Id).ToList(),
            new() { ["cmd"] = cmd, ["root"] = B(a, "root") }, ct).ConfigureAwait(false);
        return new AiToolResult(true, res, $"shell on {Ids(t)}");
    }

    async Task<AiToolResult> Connect(JsonObject a, CancellationToken ct)
    {
        var addr = S(a, "address").Trim();
        if (addr == "") return new AiToolResult(false, "Missing address.", "missing address");
        var res = await host.RunBatchAsync("connect", [], new() { ["addr"] = addr }, ct).ConfigureAwait(false);
        return new AiToolResult(true, res, "connect " + addr);
    }

    async Task<AiToolResult> Scan(JsonObject a, CancellationToken ct)
    {
        var port = I(a, "port", 5555);
        var res = await host.RunBatchAsync("scan", [], new() { ["port"] = port }, ct).ConfigureAwait(false);
        return new AiToolResult(true, res, "scan LAN port " + port);
    }

    AiToolResult SetSetting(JsonObject a)
    {
        var key = S(a, "key").Trim();
        var value = S(a, "value").Trim();
        if (key == "" || value == "") return new AiToolResult(false, "key and value are required.", "missing args");
        var msg = host.ApplySetting(key, value);
        var ok = !msg.StartsWith("ERR", StringComparison.OrdinalIgnoreCase);
        return new AiToolResult(ok, msg, $"setting {key}={value}");
    }

    AiToolResult ReadLogs(JsonObject a)
    {
        var n = Math.Clamp(I(a, "lines", 80), 10, 400);
        return new AiToolResult(true, host.ReadLogs(n), $"last {n} log lines");
    }

    AiToolResult Guide(JsonObject a)
    {
        var topic = S(a, "topic").ToLowerInvariant();
        return new AiToolResult(true, AiKnowledge.Guide(topic), "app guide" + (topic == "" ? "" : ": " + topic));
    }
}

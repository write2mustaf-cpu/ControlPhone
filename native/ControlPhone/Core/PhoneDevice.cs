using System.ComponentModel;
using ControlPhone.Scrcpy;
using ControlPhone.Video;

namespace ControlPhone.Core;

/// <summary>
/// Một điện thoại (1 ô trên lưới). Có thể có nhiều đường kết nối (USB + WiFi) — chỉ 1 đường đang dùng.
/// Mọi thuộc tính hiển thị chỉ được sửa trên luồng giao diện; gọi <see cref="Changed"/> để cập nhật ô.
/// </summary>
public sealed class PhoneDevice : INotifyPropertyChanged
{
    static int vidCounter;

    public string Id { get; internal set; }
    public int Vid { get; } = Interlocked.Increment(ref vidCounter);
    public bool Pending { get; internal set; }   // ô thông báo: máy chưa cho phép / offline / lỗi đọc thông tin

    /// <summary>addr → "usb" | "wifi".</summary>
    public Dictionary<string, string> Transports { get; } = [];
    public string? ActiveAddr { get; internal set; }
    public string? Transport => ActiveAddr != null && Transports.TryGetValue(ActiveAddr, out var t) ? t : null;
    public bool HasUsb => Transports.ContainsValue("usb");
    public bool HasWifi => Transports.ContainsValue("wifi");

    // ---- thông tin máy ----
    public string Model { get; internal set; } = "";
    public string Manufacturer { get; internal set; } = "";
    public string Android { get; internal set; } = "";
    public int Sdk { get; internal set; }
    public bool Root { get; internal set; }
    public string AndroidId { get; internal set; } = "";
    public int? Battery { get; internal set; }
    public bool Charging { get; internal set; }
    public double? Temp { get; internal set; }
    public string Ip { get; internal set; } = "";
    public bool? ScreenOn { get; internal set; }
    /// <summary>Note 9 LineageOS 20: cần file autoboot (không có thì máy tắt khi cắm cáp sẽ kẹt ở màn hình sạc).</summary>
    public bool AutoBootTarget { get; internal set; }
    public bool AutoBootOk { get; internal set; }

    // ---- trạng thái ----
    string status = "offline";
    public string Status // online | connecting | offline | unauthorized | error | authorizing
    {
        get => status;
        internal set
        {
            if (status == value) return;
            var from = status;
            status = value;
            DeviceLog.Add(Id, $"status {from} → {value}{(Error != "" ? " · " + Error : "")}", value == "error");
            Raise(nameof(Status));
        }
    }

    public string Error { get; internal set; } = "";
    public bool Zoomed => HqRefs > 0;
    public bool Paused => !Pending && Store.State.Devices.TryGetValue(Id, out var m) && m.Paused;
    public bool SoloHidden => !Pending && Store.State.Solo is { Count: > 0 } s && !s.Contains(Id);
    public bool IsOnline => Status == "online";

    // ---- giao diện ----
    bool selected, active, hasFrame;
    public bool IsSelected { get => selected; set { if (selected != value) { selected = value; Raise(nameof(IsSelected)); } } }
    public bool IsActive { get => active; set { if (active != value) { active = value; Raise(nameof(IsActive)); } } }
    public bool HasFrame { get => hasFrame; set { if (hasFrame != value) { hasFrame = value; Changed(); } } }
    public static bool Live = true; // nút "Đang xem / Đã tạm dừng" (toàn bộ)

    public DeviceMeta Meta => Pending ? new DeviceMeta() : Store.Meta(Id);
    public int Num => Pending ? 0 : Meta.Num;
    public string Label => Pending ? "" : Meta.Label;
    public IReadOnlyList<string> Groups => Pending ? [] : Meta.Groups;
    public string Serial => ActiveAddr ?? Transports.Keys.FirstOrDefault() ?? Id;
    public string DisplayName => !string.IsNullOrEmpty(Label) ? Label : !string.IsNullOrEmpty(Model) ? Model : Serial;
    public string NumText => Pending ? "?" : Num.ToString("00");
    public int VideoW { get; internal set; }
    public int VideoH { get; internal set; }

    public string BatteryText => Battery is int b ? b + "%" : "";
    public string BatteryKind => Battery is null ? "" : Charging ? "chg" : Battery <= 20 ? "low" : "";
    public string BatteryTip => Battery is null ? "" : I18n.T("Pin") + (Charging ? " " + I18n.T("(đang sạc)") : "") + (Temp is double t ? $" · {t}°C" : "");
    public bool PcKeyboardOn => !Pending && Meta.PcKeyboard;
    public bool UsbActive => Transport == "usb";
    public bool WifiActive => Transport == "wifi";

    // ---- lớp phủ trạng thái (giống bản web) ----
    public string OverlayKind
    {
        get
        {
            if (Pending || Status == "offline") return "err";
            if (Status == "connecting" && StartFails >= 3) return "err"; // lỗi lặp lại: báo rõ, không quay vòng "đang kết nối" mãi
            if (InRecovery && IsOnline) return HasFrame ? "" : "spin"; // recovery: ô luôn có hình (cùng nguồn với màn hình lớn)
            if ((Zoomed || Paused) && IsOnline) return "soft";
            if (Status == "connecting" || !HasFrame) return "spin";
            return Live ? "" : "pause";
        }
    }
    public string OverlayTitle
    {
        get
        {
            if (Pending) return Status;
            if (Status == "offline") return I18n.T("Mất kết nối");
            if (Status == "connecting" && StartFails >= 3) return I18n.T("Không khởi động được scrcpy trên máy này (Android {0})", Android);
            if (Zoomed && IsOnline) return I18n.T("Đang xem ở màn hình lớn");
            if (Paused && IsOnline) return I18n.T("Tạm dừng xem");
            if (Status == "connecting" || !HasFrame) return IsOnline && Error == "" ? "" : (Error != "" ? I18n.T(Error) : I18n.T("Đang kết nối…"));
            return "";
        }
    }
    public string OverlaySub =>
        Pending ? I18n.T(Error)
        : Status == "connecting" && StartFails > 0 && LastStartError != ""
            ? I18n.T(LastStartError[..Math.Min(220, LastStartError.Length)]) + (StartFails >= 3 ? "\n" + I18n.T("Tự thử lại mỗi phút · nhật ký: data\\logs") : "")
        : Paused && IsOnline && !Zoomed ? I18n.T("Vẫn điều khiển được")
        // máy ở màn hình sạc (LPM) không hiện trên USB: chỉ còn cách bấm nút nguồn
        : Status == "offline" && AutoBootTarget && !AutoBootOk ? I18n.T("Chưa có autoboot: máy có thể đang ở màn hình sạc — bấm nút nguồn máy này một lần")
        : "";
    public bool ShowOverlay => OverlayKind != "";
    public bool ShowSpinner => OverlayKind == "spin";

    /// <summary>Số đo hiệu năng của luồng lưới (rỗng khi chưa có khung nào).</summary>
    public Video.StreamSnapshot Perf => ThumbDecoder?.Stats.Snapshot() ?? default;

    /// <summary>Dòng số đo ngắn trên tiêu đề ô: "12 fps · 480 kbps" (kèm ms giải mã khi đo được).</summary>
    public string PerfText
    {
        get
        {
            if (!Store.Settings.ShowPerf) return "";
            var p = Perf;
            if (p.Frames <= 0) return "";
            // quá 3 giây không có khung: nói thẳng là đứng, không phô số cũ như đang chạy
            if (p.AgeMs > 3000) return I18n.T("đứng · {0:0.0} giây không có khung", p.AgeMs / 1000);
            var text = $"{p.Fps:0} fps · {p.Kbps:N0} kbps";
            if (p.DecodeMs > 0) text += $" · {p.DecodeMs:0.0} ms";
            if (p.Dropped > 0) text += $" · {p.Dropped} drop";
            if (p.Skipped > 0) text += $" · {p.Skipped} skip";
            return text;
        }
    }

    public string Tooltip =>
        $"{DisplayName}\n{Model} · Android {Android}\n{string.Join("\n", Transports.Select(t => t.Value.ToUpper() + ": " + t.Key))}{(Ip != "" ? "\nIP: " + Ip : "")}\n\n" +
        I18n.T("Click: chọn máy này · Ctrl+click: thêm/bớt vào nhóm · Nhấp đúp: mở lớn · Chuột phải: menu");

    // ---- phiên & giải mã (DeviceManager quản lý) ----
    internal ScrcpySession? Thumb, Hq;
    internal H264Decoder? ThumbDecoder, HqDecoder;
    internal int HqRefs, HqFails;
    /// <summary>Mức chất lượng đã dùng để mở luồng lưới hiện tại (để biết khi nào cần mở lại sau khi hạ mức).</summary>
    internal VideoPlan? OpenedPlan;
    internal int RestartDelayMs = 1000;
    /// <summary>Số lần liên tiếp không khởi động được scrcpy-server + lỗi gần nhất (giữ hiện trên ô trong lúc thử lại).</summary>
    internal int StartFails;
    internal string LastStartError = "";
    internal CancellationTokenSource? RestartCts;
    internal int InfoBusy, ProbeFails;
    internal bool Visible = true;      // ô đang nằm trong vùng nhìn thấy (ngoài vùng: không giải mã)
    internal long WatchSince, WatchFrames, WatchRestart; internal bool WatchKf; internal int WatchResets; internal bool Watching;

    // phiên nhận điều khiển: phiên lưới; trong lúc nó đang được thay (chuyển chế độ) thì phiên cũ vẫn giữ điều khiển; rồi tới phiên màn hình lớn
    public ScrcpySession? ControlSession => Thumb is { Running: true } t ? t : PrevThumb is { Running: true } p ? p : Hq is { Running: true } h ? h : null;
    /// <summary>Phiên lưới cũ tạm giữ điều khiển trong lúc phiên mới đang khởi động (không làm gián đoạn thao tác).</summary>
    internal ScrcpySession? PrevThumb;
    /// <summary>Khung cho ô lưới: luồng "tăng tốc" (máy đang trỏ chuột, 30 khung/giây) khi đã có hình, ngược lại luồng lưới.</summary>
    public FrameBuffer? Frames => Recovery != null ? Recovery.Output : BoostReady && BoostDecoder != null ? BoostDecoder.Output : ThumbDecoder?.Output;
    /// <summary>Máy đang ở recovery (TWRP...): hình + điều khiển qua helper riêng, không có phiên scrcpy nào.</summary>
    internal Recovery.RecoverySession? Recovery;
    public bool InRecovery => Recovery != null;
    // luồng tăng tốc cho máy đang được trỏ chuột / điều khiển (lưới chạy thưa cho nhẹ, máy đang thao tác thì mượt)
    /// <summary>Máy không có bộ mã hoá phần mềm OMX.google → dùng bộ mã hoá mặc định.</summary>
    internal bool NoSwEncoder;
    internal bool NoCodecOptions; // bộ mã hoá của máy chết khi có video_codec_options (S20+ Exynos 990)
    internal ScrcpySession? Boost;
    internal H264Decoder? BoostDecoder;
    internal volatile bool BoostReady;
    internal CancellationTokenSource? BoostOffCts;
    internal long BoostSince;
    public FrameBuffer? HqFrames => Recovery != null ? Recovery.HqOutput : HqDecoder?.Output;

    public PhoneDevice(string id) { Id = id; }

    /// <summary>
    /// Trả mọi tài nguyên native của máy này (phiên trước bộ giải mã, vì phiên đang bơm khung vào bộ giải mã) rồi quên
    /// chúng. Gọi lại lần hai trả 0 — nhờ vậy gọi được cả khi gỡ máy lẫn khi thoát app mà không sợ đóng hai lần.
    /// </summary>
    /// <summary>Đường dẫn đã yêu cầu ghi; khác null nghĩa là "đang chờ khung khoá đầu tiên".</summary>
    internal string? RequestedRecordPath;

    /// <summary>Gói cấu hình (SPS/PPS) gần nhất — cần để mở tệp MP4.</summary>
    internal byte[]? RecordConfig;

    /// <summary>Số tệp bản ghi đã chốt — tăng khi màn hình xoay giữa lúc ghi.</summary>
    internal int RecordSegmentsSeen;

    /// <summary>Tệp ghi hình đang chạy (null = không ghi). Chỉ luồng video chạm vào.</summary>
    internal Video.ScreenRecorder? Recorder;

    /// <summary>Đường dẫn tệp ghi hình đang chạy — để giao diện biết máy nào đang ghi.</summary>
    public string? RecordingPath => Recorder != null ? Recorder.Path : null;

    public bool IsRecording => Recorder != null || RequestedRecordPath != null;

    internal int ReleaseMedia()
    {
        if (Recorder != null) { Recorder.Dispose(); Recorder = null; }
        var n = MediaRelease.All(Thumb, Hq, PrevThumb, Boost, Recovery, ThumbDecoder, HqDecoder, BoostDecoder);
        Thumb = Hq = PrevThumb = Boost = null;
        ThumbDecoder = HqDecoder = BoostDecoder = null;
        Recovery = null;
        return n;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    void Raise(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));

    /// <summary>Chỉ cập nhật dòng số đo — không vẽ lại toàn bộ ô (lưới 300 máy vẫn nhẹ).</summary>
    public void RaisePerf() => Raise(nameof(PerfText));
    /// <summary>Cập nhật mọi ràng buộc hiển thị của ô.</summary>
    public void Changed() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
}

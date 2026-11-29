# AGENTS.md

Repository notes for AI agents working on ControlPhone (multi-phone Android control center).

## Layout

- `native/ControlPhone/` — the product: WPF app on .NET 9 (`ControlPhone.exe`), all engines (ADB socket client,
  scrcpy-server sessions, FFmpeg decoding, device manager, group sync, recovery, OTG/LAN).
  - `Ai/` — provider manager, DPAPI secret storage, protocol client, tool registry, agent loop, chat window.
  - `Core/` — devices, ADB, settings store, i18n, operation log, support info, `SelfCheck.cs`, plus:
    - `Crash.cs` — global exception handlers, `data/logs/crash.log` (512 KB rotation, API keys stripped), technical report.
    - `SettingsSanitizer.cs` — one clamp/validate rule set for `config.json`, `ui.json`, `ai.json` and the import dialog;
      corrections are logged to the operation log. **Add new settings here too**, otherwise a hand-edited file wins.
    - `DeviceVideo.cs` — per-phone grid/viewer resolution, fps, bitrate (null override = global). Used by
      `DeviceManager.ThumbOptions/HqOptions`; read metas with `Store.MetaOrNull` (never `Store.Meta` in hot paths).
    - `ManualOrder` (`Core/ManualOrder.cs`) — user-chosen grid order: `Normalize(present, stored)` (stale dropped, new
      appended, no duplicates), `Move(order, id, delta)` (clamped), `MovePast(full, id, neighbour, delta)` for filtered
      grids. Persisted in `Store.Ui.Order`, sort mode `"manual"`.
    - `Typing` (`Core/Typing.cs`) — text delivery: session (Unicode via clipboard paste) when open, `adb shell input text`
      for plain ASCII only; `AdbArg` escapes spaces/metacharacters; `SendAsync` returns (ok, how it went) per phone;
      `Summary(text, results)` formats OK/PARTIAL/FAIL with one line per phone. Typing is the batch op `"text"`
      (`Actions.Ops`), so it gets the queue, per-phone cancel and `Retry` (payload carries text+enter).
    - `BatchTask` (`Core/Actions.cs`) — keeps `Payload` + `DeviceIds` so `Actions.Retry` can re-run the same operation on
      `FailedIds` only; `CancelDevice(id)` cancels one phone (`ShouldSkip`), `Stop()` cancels the queue.
    - `Shortcuts.cs` — shortcut table (`Key`+`ModifierKeys` → action id) with a pure `Match`, `Gesture` for the help
      dialog and `WorksWhileTyping` so keystrokes in a `TextBox` are never hijacked; wired in `MainWindow.InitShortcuts`.
    - `UserBackup.cs` — full user-data backup/restore ZIP: `backup.json` manifest + `data.json` (devices/groups/settings/UI
      prefs/AI settings) + `chats/<id>.json`; never contains API keys; `MergeInto` merges instead of overwriting.
    - `AiStream.cs` — SSE line parser + per-provider `StreamAccumulator` (text deltas, tool-call fragments by index /
      content block, usage); pure, so the self-check feeds it recorded chunks. `AiClient.ChatStreamAsync` returns
      `null` on any stream problem and `AiAgent` then falls back to the non-streamed `ChatAsync`.
    - `DeviceLog.cs` — per-phone log: 300-line memory ring + `data/logs/devices/<safe-id>.log` (256 KB, `.log.1`
      rotation); fed by the `PhoneDevice.Status` setter and by `Actions.RunBatch`; exposed to the AI as `device_log`.
    - `SafeMode.cs` — `SessionGuard` (data/logs/session.json: start/ready marks, consecutive-failure counter) and
      `SafeMode` (session-only light profile applied inside `DeviceVideo`, never written to config.json).
    - `Updates.cs` — GitHub `releases/latest` check: `ParseTag`/`IsNewer`/`Parse`/`ShouldNotify` are pure and covered by
      the self-check; nothing is downloaded or installed automatically.
  - `MainWindow.*.cs` — partials: grid/selection, dialogs, menus, AI host bridge, support dialog, settings export,
    per-phone video (`MainWindow.Video.cs`), update prompts (`MainWindow.Updates.cs`).
- `public/` + `server/` — legacy web build (Node + plain JS). Shares `public/js/lang/*.js` translations.
- `tools/setup.js` — downloads scrcpy/adb into `vendor/` (gitignored, required before building the app).
- `docs/` — user docs; `docs/ar/` Arabic guide.

## Release discipline (learned the hard way)

`<Version>` in `native/ControlPhone/ControlPhone.csproj` **is** the release number: the workflow reads it and names every
asset from it. A tag whose number differs from the csproj produces a release whose assets carry the *old* name — v3.29.0 was
published once with `-v3.28.0-` files because the bump step was skipped by a failing shell chain (`grep -c … && python …`).
The workflow now throws when `refs/tags/vX.Y.Z` and the csproj disagree, and `tools/package_manifests.py` refuses any file
under 5 MB or without `MZ`/`PK` magic, so a downloaded 404 page can never become a "verified" manifest hash.

Order: bump csproj → build → PR → CI green → merge → `git tag -a vX.Y.Z` **on that merge commit** → push tag → wait for the
release job → download and verify the assets → only then regenerate the Scoop bucket manifest. Verify `git show vX.Y.Z:...csproj`
before tagging, not the working tree.

## Build / verify

```bash
export PATH=/workspace/.dotnet:$PATH DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1   # SDK 9 in /workspace/.dotnet; ICU missing
dotnet build native/ControlPhone/ControlPhone.csproj -c Release -p:EnableWindowsTargeting=true
dotnet publish native/ControlPhone/ControlPhone.csproj -c Release -r win-x64 --self-contained true \
  -p:EnableWindowsTargeting=true -p:DebugType=none -o dist/ControlPhone
ControlPhone.exe --selfcheck        # Windows only: translations/RTL, DPAPI, AI store, 3 protocols, tools, support
npm run i18n:check                  # key coverage per language
```

`unzip` is not installed (use Python `zipfile`); `dotnet` is not on the default PATH.

## Conventions

- Source UI strings are **Vietnamese** (`I18n.T("Đóng")`); translations live in `public/js/lang/<code>.js`, copied to
  `lang/` in the output. `ar` is complete; other languages fall back to English for keys they lack.
- RTL: `I18n.FlowDirection` is applied to windows; technical inputs (URLs, commands, keys) use `I18n.ForceLtr`.
- API keys never touch the repo or logs: `AiSecret` (DPAPI) + `AiStore` (`data/ai/ai.json`), redacted in errors.
- New AI features must go through `AiToolHost` (schema + `Sensitive` flag) so the assistant stays auditable.
- Tool output sent back to the model is truncated (`AiAgent.TruncateForModel`) and declared untrusted in the system
  prompt (rule 11) — keep both when touching the agent loop.
- `--selfcheck` is the regression suite (626 checks as of 3.42.0): every new pure helper gets a `Check(...)` line, and
  CI runs it twice (build output + installed copy from the installer).

## "The app exits by itself" — read this first
1. `data/logs/startup.log` (`Core/StartupTrace.cs`) records every startup stage with elapsed ms: `begin` → `second-instance` →
   `pre-data` → `store` → `theme` → `shown` → `ready` → `exit`. The last line says where it stopped; **no `exit` line at all**
   means the process was killed (antivirus, driver, OOM), not shut down.
2. `ControlPhone.exe --doctor` writes `data/logs/doctor.txt`: version, OS, .NET, cores, RAM, whether the data folder is
   writable, whether FFmpeg loads, config errors, crash count, the startup marks. No API keys, no phone names.
3. `Core/CrashForensics.cs` reads Windows' own records — event log 1000 (Application Error: faulting module + exception code)
   and 1026 (.NET Runtime), `%LOCALAPPDATA%\CrashDumps\*ControlPhone*.dmp`, and `Get-MpThreatDetection` — filtered by
   `Relevant()` (ControlPhone, scrcpy-server, adb.exe). Shown in `--doctor` and saved as `logs/forensics.txt` in the bundle.
   A faulting module name (`igd10iumd64.dll`, `nvoglv64.dll`, an AV shim) is the answer when nothing managed was thrown.
4. `Core/Crash.cs` writes `data/logs/crash.log`; every entry ends with the last 8 startup marks. `DiagBundle` carries both.
5. Silent exits that were real bugs and are fixed: a second instance with no reachable window (now signals the first instance
   through the `ControlPhone.Native.ShowWindow` named event, and says so if nobody answers); an exception thrown while building
   `MainWindow` (dialog + `Shutdown(1)` instead of a headless process); an exception on a background thread
   (`AppDomain.UnhandledException` shows a dialog when `IsTerminating`).

## The assistant can see the phones
`Ai/AiVision` captures a real screenshot over ADB (`screencap -p`), checks the PNG magic, downscales to `MaxWidth` (1024, never
upscaling) and re-encodes as JPEG q70 through WPF's encoders, returning `AiImage(mediaType, base64, w, h)`. `Supports(kind, model)`
guesses vision support from the model name — a wrong "no" gives a clear error instead of a 400 from the provider.
The `look` tool (sensitive, so it needs approval: screen contents are private) targets 1–3 phones and returns
`AiToolResult.Images`. Images cannot ride inside an OpenAI `tool` turn, so `AiAgent` appends them as the **next user turn** — valid
in all three protocols — and drops them with an explicit note when the model has no vision.
`AiClient` body builders emit `image_url` data URLs (OpenAI), `image` base64 blocks (Anthropic) and `inline_data` (Gemini) only
when a message carries images; text-only turns keep the old plain-string shape. `AiMessage.Images` is `[JsonIgnore]`, so chats on
disk never grow by megabytes of base64.

## Recording is managed MP4, and ffprobe is the test
The package ships `avcodec`/`avutil` only — there is no `avformat` and no `ffmpeg.exe`, so recording is `Video/Mp4Writer.cs`
plus `Video/Avcc.cs`. Verify with `ffmpeg`/`ffprobe` on Linux: synthesize H.264 (`-f lavfi -i testsrc2 … -bsf:v h264_mp4toannexb
-f h264`), split it into access-unit packets, feed the real `ScreenRecorder`, then require exact `nb_read_frames`, resolution and
duration. Clamping non-monotonic PTS breaks B-frames — that is why `ctts` exists. A `moov` cannot be rewritten in place while
samples follow it: append the new one and rename the old to `free` (appending two real `moov` boxes silently truncates the
recording for ffmpeg, which reads the first). Rotation must split the file and each segment must start on an IDR.
3.42.0 replaced that design with fragmented MP4 (`moof`+`mdat` every 30 frames, `trun` v1 composition offsets, `mvex`/`trex`):
playable while recording, ≤1 s lost on a kill, constant memory. In `trun`, `data_offset` must account for the **16-byte
largesize `mdat` header** — an 8-byte assumption shifts every NAL and produces "Invalid NAL unit size" floods.

## Native handles have no second chance
`H264Decoder` wraps `avcodec` allocations and has **no finalizer**: a dropped reference leaks native memory silently, and the
managed heap view shows nothing. Anything per-phone that implements `IDisposable` goes through `PhoneDevice.ReleaseMedia()`,
which `DeviceManager.Remove` and `Dispose` both call. Same rule for buffers: `FrameBuffer.BeginWrite` refuses absurd sizes
rather than trusting a phone's reported dimensions.

## A preset must be able to *clear*, not only to set
`FleetPreset.ApplyTo` overwrites the six level fields even with `null` — that is the only way to hand a phone back to the shared
level. Anything that "applies settings to many devices" must have the same property, or devices get pinned forever. And any CSV
this app writes gets `FleetExport.Cell`: BOM for Excel, quotes only when needed, and a `'` in front of `= + - @`.

## A flapping phone must be named, not debugged
`Core/Flap` keeps a **32-slot ring per phone** and answers `IsFlapping` when there are 4+ drops in 10 minutes. `DeviceManager.GoOffline`
is the only place that marks an offline device now (it records the drop and raises `RestartDelayMs` to 15 s once flapping), and
`Diagnostics.ForDevice` reports flapping before any log rule — a loose cable masquerades as a frozen app, a dead stream and a broken
decoder all at once. Keep the ring bounded: any per-device history in this app must have an explicit `Max…` constant and a check.

## Words beat pixels when you need exactness
`Ai/AiUiTree` parses `uiautomator dump` XML into `Node(Text, Desc, Id, Cls, Clickable, bounds)`: zero-size nodes and the full-screen
root frame are dropped, an **empty EditText becomes "(input field)"** (the model must know where typing is possible), and the list
is sorted top-then-left. `Find` tries exact text/desc, then partial, and `Rank` puts clickable and smaller nodes first — it returns
**all** candidates so the caller can refuse ambiguity instead of picking one. `Parse` survives a dump cut mid-write by closing the
root element, and garbage returns an empty list rather than throwing.
Tools: `screen_text` (sensitive — it is screen content) lists the tree compactly with `★` for tapables and screen-pixel centres;
`tap_text` finds a control by label or resource id, refuses when several share the label (lists them, wants `index`), maps the
centre through `AiUiTree.TryCenter` → `AiVision.TryNormalize` → `IAiHost.TapAsync`. Use it before `look`: it needs no vision model
and cannot be fooled by DPI or language.

## The installer must never fail silently
`Core/InstallCheck` verifies a copy of the program: `Required` files (`ControlPhone.exe`, `ControlPhone.dll`, `lang/en.js`,
`lang/ar.js`) decide usability, `Functional` files (`scrcpy/adb.exe`, `scrcpy/scrcpy-server`, two docs) only warn, then it
probes write access on `data\` and `logs\` and the free space on that volume (`MinFreeBytes`). An empty file counts as damaged,
not present. `--verify` prints the report, writes `logs/install-check.txt` and exits 2 when a required file is missing; `--repair`
recreates the folders and never touches user files.
`packaging/ControlPhone.iss` sets `SetupLogging=yes`, `UsePreviousAppDir/Tasks/Language/Group/SetupType`, `CloseApplications`,
and in `[Code]`: refuses 32-bit Windows with a plain message, and after install checks that `ControlPhone.exe` exists and has a
readable version — otherwise it names antivirus quarantine and prints the setup log path. Uninstall keeps `data\` (only `logs\`
and `*.tmp` are removed) and clears a `ControlPhone` Run value if one exists.
CI proves the whole lifecycle on `windows-latest`: clean install → `--verify` → `--selfcheck` → seed `data\user-marker.txt` →
install over it (version check + marker survives) → uninstall (exe gone, marker kept) → reinstall → `--verify` again.

## Seeing is not enough without touching
`tap` closes the loop: the model reads a screenshot, names a pixel in **that image**, and `AiToolHost` converts it with
`AiVision.TryNormalize(x, y, imgW, imgH)` (returns false outside the image, on NaN, or on a zero size — a guessed coordinate
would land somewhere else on a real phone). `lastShot` remembers the image size per device, filled by `look`, so `tap` refuses
to run before a screenshot exists: "call look first" instead of tapping a guess.
`IAiHost.TapAsync/SwipeAsync` take **normalised 0..1** coordinates: over the live scrcpy session (`ControlMessages.ActionDown/
Move/Up`, `Send` is thread-safe and uses an unbounded queue) or, with no stream open, via `adb shell input tap|swipe` using the
device's real resolution from `wm size` (cached per address). Swipes are 10 interpolated moves over `ms`. Hold ≥ 500 ms becomes
`input swipe x y x y ms` on the ADB path and a delayed Up on the scrcpy path.

## Retries, DPI and long paths
`Ai/AiRetry` decides what is worth sending again (`Transient`: 408/425/429/500/502/503/504/529 — not 401/403/404, which only
cost money), how long to wait (`DelayMs`: honour `Retry-After` from seconds or an HTTP-date, otherwise exponential from
600 ms, capped at 30 s), and how to say it gave up (`tried 3× · HTTP 503`). `AiClient.SendAsync` uses it; streaming returns
null on a bad status so the caller falls back to the non-streaming path, which retries.
`native/ControlPhone/app.manifest` is referenced by the csproj and sets PerMonitorV2 DPI (high-DPI and multi-monitor without
blur), `longPathAware` (data dirs and APK paths past 260 chars) and the Windows 10/11 `supportedOS` GUID. The installer
(`packaging/ControlPhone.iss`) already pins `MinVersion=10.0.17763`, `x64compatible`, a stable AppId for upgrades and
`CloseApplications`.

## The assistant fails over, and leaves a receipt
`Ai/AiRouter.Chain(providers, preferredId, now)` orders who to try: selected provider → default → other usable ones (most
recently successful first). Unusable = no base URL, no model, or no key **and** not a localhost URL (Ollama needs no key).
A provider that failed in the last `FailureCooldown` (5 min) goes to the back of the queue, never out of it. The chain is
capped at `MaxCandidates` (3) so one broken service can't burn every quota. `AiAgent` walks the chain per round, keeps the
provider that answered for later rounds, and marks `AiProvider.LastError/LastErrorAt` on failure.
`Ai/AiAudit` appends one JSON line per tool run (and per provider failure) to `data/ai/audit.jsonl`, rotating at 1 MB:
tool, targets in the arguments, duration, result. `AiAudit.Redact` masks `sk-…`, `AIza…`, bearer tokens, `api_key=…` and any
long base64 run before writing — a key pasted into a tool argument never reaches the file. The `read_ai_audit` tool exposes
the tail to the assistant, `AiAudit.Clear()` lets the user erase it.

## A frozen tile heals itself
`Core/StreamWatchdog.Decide(online, video, msSinceProgress, attempts, msSinceRestart)` is the whole policy, pure and tested:
< 2.5 s → `None`; then `KeyFrame`; past 6 s → `Reset` (wake the decoder + keyframe), up to `MaxAttempts` (3); then
`Restart` — at most once per `RestartCooldownMs` (60 s). `DeviceManager.WatchTick` applies it; `RestartThumb` keeps the old
session answering touches until the new one runs (same hand-over as `SyncThumbMode`) and writes one line to that phone's log.
Before 3.30.0 the tracker asked three times and then **gave up** — the tile kept an old frame, the dot stayed green, and a dead
stream looked like a still phone. Only the thumb stream is watched; the HQ (zoomed) stream is not yet.

## AI streaming: a cut answer is still an answer
`AiClient.ChatStreamAsync` keeps whatever text arrived when the stream breaks (timeout, dropped socket) and returns it with
`AiReply.Incomplete = true`; only a break *before any text* returns null, which is the one case where the caller retries with
the plain call. Half-received tool calls are dropped on purpose — their JSON may be truncated. `AiAgent` appends a visible
"answer was cut off" line so a partial reply cannot be mistaken for a complete one. Never re-send a whole request because the
stream ended early: that is the user's money.

## Data files
- Settings: `data/config.json` (shared with the web build), UI prefs: `data/native-ui.json` — read `Store.UiFilePath`,
  never hardcode the name. The old `ui.json` name was a real bug in the diagnostics bundle.

## Translations
- Source language is Vietnamese: `I18n.T("<Vietnamese>")`; packs live in `public/js/lang/<code>.js` and are loaded from
  `lang/<code>.js` next to the exe. Arabic and English are complete (912 keys each); de/fr/zh-CN/zh-TW still miss ~167.
- `node tools/i18n-native.js --strict` runs in CI and fails when ar or en miss a string. The extractor skips
  `Core/SelfCheck.cs` (test fixtures) and interpolation fragments — do not "translate" those.
- Self-check asserts the whole ar pack: no value left in Vietnamese, every value has Arabic script, `{n}` placeholders kept.

## Performance layer
- `Video/StreamStats` is the only place that counts frames/bytes per stream (fps over a 1 s window, kbps stored ×100 so a
  rounding step cannot zero it, EWMA decode time, dropped frames). `H264Decoder.Stats` updates it from `Feed`.
- `Core/AdaptiveQuality.QualityGovernor` is the pure decision engine: 2 consecutive stressed samples lower bitrate → fps →
  resolution, 4 healthy samples raise them back, 4 s/6 s cooldown, hard floor/ceiling, even resolutions. Tested with an
  injected clock — never assert on wall-clock time.
- `Core/AutoQuality` runs it every 2 s for phones whose grid stream is live, stores the learned level in
  `DeviceMeta.AutoMaxSize/AutoFps/AutoBitRate` and reopens only that phone's stream when it has to go lower.
- `DeviceVideo.ThumbBase` = what the user asked for, `DeviceVideo.Thumb` = base clamped by the learned level. A manual
  override always wins over a learned value; never write learned values into the manual override fields.
- A stream that stops sending frames must stop claiming bandwidth: `StreamSnapshot.Kbps` is 0 after 1.5 s of silence and
  `AgeMs` reports how old the last frame is. `H264Decoder` counts pre-key-frame skips with `Skipped()`, never `Dropped()`.
  The governor ignores stalled streams (`AgeMs > 3000`) — a sleeping phone must not drag its quality down.
- `Core/LoadBudget` is the only place that decides what a *group* of streams may cost: `PixelsPerSecond(size, fps)` is the
  cost unit, `SharePerStream(streams, cores)` the per-stream share, `Fit()` the reduction order (long side to 480 → fps →
  size, floor 240p/5 fps). `ActiveShare` is refreshed by the 2 s tick and applied inside `DeviceVideo.Thumb` and as the
  governor's ceiling, so a new stream opens already inside the budget. `Fit` also scales the bitrate with the pixel ratio
  (floor `MinBitRate` = 120 kbps) — cutting the picture while keeping 600 kbps wastes USB on 300-phone rigs. Self-cleaning:
  `SetActive(0, …)` = no cap; `MainWindow.NotifyBudget` tells the user once when the grid gets lighter.
- `Store.Flush`/`FlushUi` run on a `Timer` thread: their bodies are wrapped in try/catch and record `Store.SaveError`, because
  an exception there would terminate the process, not just fail a save.
- UI: `PhoneDevice.PerfText` (fps · kbps · decode ms) in the tile header, refreshed by `RaisePerf()` so 300 tiles do not
  re-render every 2 s. AI tools: `get_stream_stats`, `diagnose_device`, `set_stream_quality`.

## AI conversation window
- `AiAgent.Window(messages, max=60)` is the only thing sent to a provider: it keeps the last N turns, starts at a `user`
  turn, drops unanswered tool calls and orphan tool results. Trimming blindly breaks OpenAI (400 on `role: tool` without
  its `tool_calls`) and Anthropic (first message must be `user`) — a chat then fails forever until deleted.

## Design system
- Every colour comes from `Theme.Palette` (key → dark/light hex) and is applied as `DynamicResource`, so switching theme is a
  value swap; `Theme.Apply` also rebuilds the `AccentGrad` gradient. Never hardcode a hex in XAML or code.
- Tokens: radii `Theme.RCtl/RCard/RPill` (used via `{x:Static local:Theme.*}`), font scale `FsCap < FsBody < FsH2 < FsH1`,
  `Theme.ThemeInvariant` lists colours that are intentionally identical in both themes (screen, scrims on the phone image).
- Self-check enforces WCAG: body text ≥ 7:1, muted/status colours ≥ 4.5:1, white on the gradient ends and on toasts ≥ 4.5:1,
  and that every `Theme.Required` key exists. Adding a colour means adding a check-worthy contrast pair.
- Controls are templated in `App.xaml`: buttons tint on hover with an overlay (works on gradients too) and show a keyboard
  focus ring; shadows are limited to tooltips, popups, primary buttons and the hovered tile so the grid stays cheap.

## AI device targeting
- `AiToolHost.MatchOne(devices, token)` is the only place a device token becomes a phone: id, number (`3` or `#3`),
  exact name, then a unique partial name. Ambiguous or unknown tokens are refused and `Resolve` throws — sensitive tools
  must never run on a phone the user did not name.

## PC keyboard mode
- `PcKeyboard` installs an invisible IME. Turning it off must never leave the phone without an on-screen keyboard:
  `PcKeyboard.RestoreOrder(prev, available)` drops a saved IME that no longer exists and falls through to any other
  installed keyboard. `DisableAsync` keeps our IME enabled when every attempt fails.

## Release assets
- `Updates.PickAssets` chooses the installer and the runnable ZIP from a release's asset list **by name** (`Setup…`,
  `…-win64.zip`), skipping `manifests`/`symbols`/`source` archives and zero-size entries. Never pick "the last .zip" —
  every release since 3.15 also carries `ControlPhone-v<ver>-manifests.zip` (~2 KB).

## Packaging
- `tools/package_manifests.py` — generates winget (3 YAML) + Scoop (1 JSON) + `manifests.json` from the real release
  files; computes SHA256, refuses renamed/missing artefacts, re-reads what it wrote. CI runs it after the installer step
  and attaches `ControlPhone-v<ver>-manifests.zip` to the release.
- Scoop bucket repo: `write2mustaf-cpu/scoop-controlphone` (`bucket/controlphone.json`). Keep `persist: "data"` — the app
  stores config, device logs and API keys in `<app>\data`.
- CI cannot run `winget validate` or `scoop install` (neither exists on the runner) — state that instead of implying it.

## Gotchas

- Git pushes from this environment are read-only for `write2mustaf-cpu/ControlPhone` (integration token, 403);
  commits must be pushed by the user or a token with `repo` + `workflow` scope.
- `.github/workflows/windows-release.yml` needs the `workflow` scope to be pushed.
- The repo is a shallow clone; `git fetch --unshallow` before history-dependent operations.

## 3.40.0 shipped (v3.40.0, PR #44, merge 28cebdb, CI 609 passed, release run 46227405274)
- Screen recording: `Video/Avcc.cs`, `Video/Mp4Writer.cs`, `Video/ScreenRecorder.cs`; HQ ref taken while recording, thumb fallback;
  feeds from both packet hooks; stops via `ReleaseMedia`; menu toggle + ar/en strings; guide section `6د` in `docs/ar/GUIDE-ar.md`.
- Verified with ffmpeg/ffprobe on Linux against the real code (90/60/45/90-jitter/0 cases). B-frames need `ctts`; do not clamp PTS.
- Assets: Setup 60,582,910 B sha256 `623e16ec…`, zip 84,358,689 B sha256 `f7d79d39…` (435 entries, integrity ok). Scoop bumped (commit 4f2a06c0).
- Not done: recording is video-only; no physical-phone run; winget-pkgs still blocked on token scope.

## 3.41.0 shipped (PR #45, merge 96d73c3, CI 621 passed, release run 46229503855)
- `Mp4Writer.Checkpoint()` every 150 frames: append new `moov`, then rename the previous to `free` (never truncate — two real
  `moov` boxes make ffmpeg read the stale one and silently drop the tail). One chunk per sample (`stsc` 1/1/1, absolute `stco`).
- `ScreenRecorder.PushConfig` splits to `name (2).mp4` on changed SPS/size; every segment must start on an IDR (`Skipped` counts drops).
- ffprobe: 180/6.000 s normal; 160 then killed → `.part` = 150/5.000 s; rotation 360×640→640×360 = 45/1.5 s + 60/2.0 s.
- Assets: Setup 60,588,267 B sha256 `f6c493db…`, zip 84,363,025 B sha256 `27cce5cc…` (435 entries, integrity ok). Scoop `9af090d0`.
- Open: crash loss bounded by ~5 s; two files on rotation; video-only; still no physical-phone run; winget blocked on token scope.

## 3.42.0 shipped (PR #46, merge 9cf2508, CI 626 passed, release run 46316358150)
- Fragmented MP4: `ftyp`, one `moov` (`mvex`/`trex`, empty stbl), then `moof`+`mdat` every 30 frames with `tfhd`/`tfdt`/`trun` v1
  (signed composition offsets). Playable while recording; a kill loses ≤ 29 frames; memory constant. `free`-box checkpoint hack removed.
- ffprobe: 180/5.998 s/6 fragments; 90 B-frames/2.999 s; 100 then killed → 90/2.999 s; copy at frame 65 → 60/1.999 s; rotation ok; seeks ok.
- `trun.data_offset` must be `moof + 16` (largesize mdat header), not `+8`.
- Assets: Setup 60,586,098 B sha256 `5dcceca7…`, zip 84,363,850 B sha256 `58da45d9…` (435 entries, integrity ok). Scoop bumped.
- Open: crash loss ~1 s not 0; two files on rotation; video-only; no physical-phone run; winget blocked on token scope.

## winget submission state (2026-11-29)
- Fork `write2mustaf-cpu/winget-pkgs` exists (parent microsoft/winget-pkgs). Branch `controlphone-3.42.0` holds
  `manifests/w/Write2Mustaf/ControlPhone/3.42.0/` (3 files, compare = ahead_by 3, no conflicts).
- The fine-grained PAT can push to the fork but **cannot open the PR** on microsoft/winget-pkgs
  (`403 Resource not accessible by personal access token`): it needs "Pull requests: write" for that repo, which a
  fine-grained token can only get if the org allows it. Use the compare URL instead:
  https://github.com/microsoft/winget-pkgs/compare/master...write2mustaf-cpu:controlphone-3.42.0?expand=1
- The CLA (cla.opensource.microsoft.com/microsoft/winget-pkgs) must be signed by the account owner; an agent cannot accept it.
- `winget validate` / `winget install --manifest` cannot run in this Linux environment, so those PR checkboxes stay unchecked.
- Never commit the token; it was supplied in chat and should be rotated after use.


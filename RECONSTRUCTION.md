# Medal.tv — Recording & Clipping Reverse-Engineering Report

Target: `C:\Users\Zaid Ath\AppData\Local\Medal\` (Medal 2649.724.1, recorder 2649.4062.1)
Goal: enough detail to rebuild a lightweight screen recorder + clipper (no social/login/upload).

Artifacts produced during analysis:
- `asar-extracted/` — unpacked `app.asar` (Electron renderer/overlay/main bundles)
- `rea-analysis.json` — REA graph of the asar (~247 MB)
- `decompiled/Recorder.Shared/Recorder.Shared.decompiled.cs` — full decompilation of the recorder's core library (123k lines, all `MedalEncoder.*` namespaces)
- `decompiled/MedalEncoder/MedalEncoder.decompiled.cs` — entry-point assembly

---

## 1. Architecture

Medal is two processes:

| Process | Role |
|---|---|
| `current\Medal.exe` (Electron, 247 MB) | UI shell: settings, library, overlay window, clip editor, upload/social. Talks to recorder over WebSocket JSON-RPC. |
| `recorder-2649.4062.1\MedalEncoder.exe` (.NET Framework 4.6.2, apphost ~266 KB) | The actual recorder. All logic lives in `Recorder.Shared.dll` (shared with `MedalToast.exe`). Spawned as `MedalEncoder.exe --electronPort <port> --environment <env> --wsComms`. |

The recorder is **not** ffmpeg-based for capture. It uses a proprietary native library **`scope.dll`** (~10.9 MB, 197 C exports, P/Invoke'd via `ScopeSharp.dll`) which implements the whole media pipeline on GPU:

```
vcap (video capture) → vftee → vstab (frame stabiliser/dedup) → vpro (processor:
resize/overlay/webcam/KBM) → venc (hardware encoder) → vptee ─┬→ outputs:
                                                              ├─ VideoBuffer ring buffer (Clip mode)
                                                              ├─ Muxer→FileWriter (FullSession mode)
                                                              └─ WHIP/WebRTC output (Broadcast mode)
acap (audio capture, per device/process) → astab → apro (mixer/gate/NS) → aenc → aptee ─┬→ same outputs
```

scope.dll also provides: `scope_icap_*` (input-event capture: mouse/keyboard into the clip buffer), `scope_io_*_buffer_*` (memory/disk/mmap ring buffers + `scope_io_buffer_export`), `scope_mux_*` (mp4/mkv muxer), `scope_vpro_*` (overlay/rescale effects), `scope_venc_*` (encoder caps/create cpu/gpu), `scope_vid_frame_*`, `scope_dict_*`, `scope_pipeline_*` (graph lifecycle + stats callbacks).

Supporting native pieces in the recorder folder:
- `ffmpeg7.exe`, `ffprobe.exe`, `ffprobe-recorder.exe`, `avcodec-61…` — used for clip recovery, probing (`MediaUtil.ProbeClip`), thumbnails, and misc transcodes, **not** the main pipeline.
- `libdshowcapture.dll` — webcam/capture-device ingest (dshow).
- `NAudio.dll` — WASAPI session enumeration for per-process audio.
- `Host\medal-hook64-v2.dll`, `inject-helper64-v2.exe`, `medal-openxr64.dll`, `medal-steam-hooks64.dll`, `VulkanCaptureInitializer` — injected into games to grab frames via texture (`InjectionCapture`/`TextureSource`) and to track VR/OpenVR input.
- `Plugins\` — per-game plugins (BepInEx doorstops, CS2 `boiler-writter.exe`, Fortnite `GameEventParser.exe`, Rocket League/REPO DLLs) feeding auto-clip events.
- `libvosk.dll` + `scope_adn_*.rnnn` — offline voice commands ("Medal clip that").

## 2. IPC: Electron ↔ Recorder

Transport: **JSON-RPC 2.0 over WebSocket** (`System.Net.WebSockets` client inside recorder; Electron runs the WS server).

- Recorder connects **outbound** to `ws://127.0.0.1:{electronPort}` with header `medal-recorder-token: <token>` (`WSConnection.ConnectAsync`, decompiled line ~2598).
- First request must be `handshake` with `{supportedVersions:[1], preferredVersion:1}` → returns `{version, capabilities}`.
- Library: `StreamJsonRpc` (`JsonRpc`, `JsonRpcMethod` attributes).
- Heartbeat + graceful disconnect; `shutdown` RPC kills the recorder.

### Methods the Electron app can call (WSHandlers, ~line 1524)

`ping`, `settings` (push full settings list), `deleteAllCustomGameSettings`, `deleteCustomGameSettings`, `gamePluginsInstalled`, `installGamePlugin`, `uninstallGamePlugin`, `hardwareId`, `windowsGameMode`, `activeDisplays` (returns monitors, optional screenshots), `availableAudioDevices`, `availableMicDevices`, `getDefaultAudioDevices`, `webcamDevices`, `gameSoundAudioDevice`, `micAudioDevice`, `deleteTargetProcess`, `setTargetProcess` (manual game targeting), `getTargetedProcesses`, `getActiveProcesses`, `setGameRequestId`, `switchGameRecording`, `audioProcesses` (WASAPI sessions), `micTesting`, `voiceCommandsTesting`, `soundAlertTest`, `clipRecovery`, `toggleBroadcast`, `toggleSessionRecording`, `executeInputAction`, `shutdown`, `startHotkeyListening`, `stopHotkeyListening`, `suspendHotkeys`, `autoClipEvents`.

### Requests the recorder makes to Electron (WSRequests / `Desktop.Requests`)

`ClipSaved`, `ClipFailed`, `StartRecordingSession`, `SaveBookmark`, `Callback`, `GetMedalUser`, `GetSettings`, `GetCustomGameSettings`, `SendAvailableEncoders`, `ldFlag`, plus event/telemetry pushes. **For a rebuild, all of these can be stubbed or removed** — the recorder only needs `GetSettings`/`settings` push and `ClipSaved` (which is where the file path is handed to the UI).

### The one method that matters

`executeInputAction` with `IConnection.InputActionData { Action, Source }` → `InputActions.Execute(action, triggerType)` (line ~71041). Action strings:

- `clip` — export last N seconds from ring buffer (`clip;length=30` overrides duration; `;bookmark=true` attaches bookmark)
- `screenshot` — grab current frame → PNG
- `bookmark` — marker in session recording (requires FullSession output)
- `segment_toggle` — toggle continuous recording on/off
- `switch_game` — retarget recording to another window/process
- `disable_overlay` — hide the in-game overlay
- `callback;event=<name>` — forward to UI
- `ptt_hold` — push-to-talk mic gating (only on press/release hotkey path)

Hotkeys are configured via the `Hotkeys` setting: array of `{device:"keyboard", inputs:"F8", type:"short_press", action:"clip;length=30"}`. Default shipped config: **F8 → clip**. The recorder captures input itself (`InputManager`, `InputPipeline`/`scope_icap`) so hotkeys work while a game has focus; `startHotkeyListening` lets the UI rebind keys.

## 3. Recording pipeline details (decompiled `Recorder.Shared.dll`)

### Targets (`IRecordingTarget`)
- `TargetScreen` — whole monitor (`ScreenSource`, `scope_vcap_screen_mode` AUTO → picks DXGI/NvFBC/WinRT/BitBlt)
- `TargetWindow` — game window (`WindowSource`, `scope_vcap_window_mode` AUTO/DXGI/NvFBC/WinRT/BitBlt)
- Injection path — hooked game texture (`TextureSource`, `InjectionCapture`) for zero-copy game capture
- `TargetProcess` — process/audio tracking host

`UpdateVideoCaptureConfig` chooses capture mode per target; `PreferGameCapture`, `ForceWindowCapture`, `AdvancedWindowCapture`, `ExperimentalCapture`, `HDRCompatibility` (adds `SCOPE_VCAP_FLAG_PREFER_HICOLOR`), `ShowCursor` (adds `SCOPE_VCAP_FLAG_SHOW_CURSOR`) are the relevant toggles.

### Encoder setup (`RecordingSession.CreateConfig`, ~line 44990)
- GPU selection: enumerate adapters by VRAM; encoder runs on `VideoEncodeLUID` (may differ from capture GPU).
- Codec: `Codec` setting (`H264` default; `EnableAV1` remote flag exists) → `scope_vid_codec`. Broadcast mode forces H.264 + CBR.
- `frameRate = TargetFPS` (default 60), `bFrames = 0`, `gopSize = fps*0.4`, H.264 profile HIGH.
- Rate control: `Bitrate` setting is **Mbps** (default 10 → 10,000,000 bps), scaled up if output res > configured res. ABR (`targetBitrate`, `maxBitrate = bitrate * AverageBitrateMaxRatio`) or CBR (`bitrate`) + `vbvBufferSize = bitrate*2`.
- Output size: `CalculateOutputResolution` — `Resolution` setting (preset or custom WxH) + `AspectRatio` (Native/Crop/16:9 etc.) clamped to encoder min/max frame size.
- `FpsMode`: VFR (default) or CFR → `scope_vid_fps_mode`.
- `UseVideoStabilizer` default true → `VideoFrameStabiliser` (dedup static frames).

### Audio (`UpdateAudioConfig`, ~line 44318)
- `AudioModeConfig` JSON: `type:"allPcAudio"` (loopback devices + mic) or `type:"splitByProcess"` (per-app audio: game-audio, Discord, MedalEncoder itself — the Electron defaults we saw in `main.min.js`).
- Devices: `scope_acap_devtype` LOOPBACK (game/PC audio) and CAPTURE (mic). `scope_acap_create_process_target` enables **per-process loopback** (WASAPI process capture) — that's how Medal gets game-only audio.
- Format: float32 stereo 48 kHz (`DefaultAudioProperties`), 10 ms capture period.
- `apro` processor: per-source volume, mic noise gate (`MicNoiseGateEnabled/Threshold`), noise suppression (`MicNoiseSuppressionEnabled`), mono mic merge, limiter (`AudioOutputLimiterEnabled`).
- Outputs: typically one mixed "Game" track; `MultipleAudioTracks` can produce separate tracks.
- PTT (`ptt_hold`) gates mic via `EncoderEvent.PushToTalkActivate/Deactivate`.

### Overlays (`ScopePipelineConfig.Overlays`)
- `OverlayType.Webcam` — dshow webcam as second `VideoInputStream.DeviceSource`, letterboxed into corner via `scope_vpro` rescale.
- `OverlayType.KBM` / `Controller` — keyboard/mouse and gamepad event overlay drawn by recorder (`KbmOverlay`, `ControllerOverlayDrawer`, SkiaSharp) — this is the "Medal overlay" showing inputs; data also recorded via `InputCapture` for post-edit.

## 4. Clipping — the core feature

`OutputMode.Clip` adds a `ClipOutput` (`IRecordingOutput`) to the pipeline (line ~66304):

- Creates `VideoBuffer` + one `AudioBuffer` per audio output via `scope_io_vid_*_buffer_create` / `scope_io_aud_*_buffer_create`.
- Buffer length = `target.MinClipBufferLength` = `MaxClipLengthHandler.MaxClipLength(target)` — derived from the **largest `clip;length=N` hotkey** (and voice commands). Practically 15 s–10 min; memory buffer if `InMemoryBuffer` and ≤300 s, else **disk buffer** at `<ClipFolder>\Temp\RecordingBuffer\buffer-{name}-{time}.{id}.bin`.
- Buffers sit on `VideoOutputTee`/`AudioOutputTees` — i.e., they record **encoded packets**, not raw frames. Cheap.
- An `InputCapture` (`scope_icap`, event types mask 62) records mouse/keyboard/controller events alongside, retrievable per clip for the editor overlay.

On `clip` action → `EncoderEvent.SaveClip` → `RecordingState.SaveClipImpl` → `RecordingSession.Clip(metadata)` → `ClipOutput.Clip()` → `SaveClipAsync`:

1. `ClipExportRequest`: `ClipFilePath = MediaUtil.GenerateClipPath(title, ".mp4")`, `TargetClipLengthSeconds` = min(requested `clipDurationSec`, buffer length, max user clip length).
2. `SaveVideoFile` → `Exporter.Export(videoBuffers, audioBuffers, duration, muxSettings, filename)` — scope.dll remuxes the last N seconds of buffered packets into MP4 with `SCOPE_MUX_FLAG_FASTSTART` (moov up front). Optional `ExportFromTimestamp` for marker-based clips.
3. `MediaUtil.ProbeClip` runs `ffprobe-recorder.exe` to verify the file has video.
4. `Desktop.Requests.ClipSaved(...)` notifies Electron with the path + metadata (game title, capture type, uuid, clip/session type). Electron then indexes it into its SQLite `contents` table, generates thumbnail/film-reel via ffmpeg, shows toast.
5. `ClipCooldownSeconds` (~1 s, remote-configurable) rate-limits clip spam.

**File naming**: `<ClipFolder>\Clips\<GameTitle>\<prefix><GameTitle><yyyyMMddHHmmssfff>.mp4`. Default ClipFolder is a `C:\Medal`-style videos dir (`ClipFolderHandler.GetDefaultFolder`).

### Session recording (`OutputMode.FullSession`, `FullSessionOutput`)

Continuous recording to a file instead of/in addition to the ring buffer:
- Container: `Config.SessionContainerFormat` (default **mkv**, MP4 option with hybrid-fragmented flag).
- Path: `MediaUtil.GenerateClipPath(title, ".mkv")` → `...\Clips\<Game>\...mkv` (sessions live among clips; `SessionType` = "FullSession"/"ManualRecording").
- Pipeline: `VideoPacketQueue`/`AudioPacketQueue` → `Muxer` → `FileWriter` (all scope objects).
- `segment_toggle`/`toggleSessionRecording` RPC toggles `ManualRecordingEnabled` → adds/removes the FullSession output live.
- `bookmark` action marks a timestamp inside the session (stored via `Desktop.Requests.SaveBookmark`).
- Session min duration enforced; on stop, file finalized and `StartRecordingSession`/`ClipSaved`-style notification sent to UI.

### Screenshot

`ScreenshotExporter.ExportFromFrame` takes the latest `IVideoFrame` from the pipeline tee, `frame.Export(path)` → PNG at `<ClipFolder>\Screenshots\<Game>\...png`, copies to clipboard, notifies UI. 1-second cooldown.

## 5. State machine & auto-recording

`EncoderMachine` (Appccelerate state machine, ~line 50593):
`SelectTargetState` → (`AttemptRecording`) → `AttemptRecordingState` → (`StartRecording`) → `RecordingState` → (`StopRecording`) → back.

- Game detection: `RequestGame`/`GameScanner`/`CustomGameDatabase.db`/`MedalGameInfo.db` maintain a process→game DB; `TargetWindow`/`TargetProcess` appear when a known game runs; `PassiveGameSwitchEnabled` auto-switches target; `switch_game` action / `switchGameRecording` RPC retarget manually; `DetectAllGames` records any fullscreen app.
- On target change while recording: pipeline restart (`EncoderEvent.RestartRecording`) or output-mode update.
- `RecordingSessionManager` owns the active `RecordingSession`; `RecordingSession` builds `ScopePipelineConfig`, starts `ScopePipeline`, manages outputs (Clip / FullSession / Broadcast=WHIP stream).

## 6. Settings model (sent via `settings` RPC; `IConnection.SettingObject {key, value, categoryId}`)

Recorder-side `Settings` class (per-category = per-game overrides on top of a global category). Relevant keys + defaults:

| Key | Type | Default |
|---|---|---|
| `Resolution` | WxH preset | High (720p class) |
| `TargetFPS` | int | 60 |
| `FpsMode` | VFR/CFR | VFR |
| `Bitrate` | double, **Mbps** | 10 |
| `Codec` | string | "H264" |
| `Encoder` | "GPU"/"CPU" | GPU |
| `AspectRatio` | string | "Custom" |
| `ClipFolder` | path | auto (Videos/Medal) |
| `Hotkeys` | HotkeySettings | F8 → `clip` |
| `FullSessionMode` | bool | false |
| `ManualRecordingEnabled` | bool | false |
| `RecordingEnabled` | bool | true |
| `InMemoryBuffer` | bool | true |
| `ShowCursor`, `HDRCompatibility`, `ShowOverlay` | bool | false/false/true |
| `MicEnabled`, `MicSoundGain`, `SelectedMicDevice`, `MonoMicAudio` | | true/50/auto/false |
| `MicNoiseGateEnabled/Threshold`, `MicNoiseSuppressionEnabled` | | false/-100/false |
| `AudioModeConfig` | JSON | splitByProcess {game-audio, MedalEncoder, Discord} |
| `MultipleAudioTracks` | bool | true |
| `SelectedAudioDevices`, `DiscordAudio`, `GameAudioOnly` | | per-app |
| `WebcamOverlayEnabled/Position`, `SelectedWebcamDevice`, `VideoOverlayConfig` | | off |
| `KbmOverlayEnabled/Layout/Position` | | off |
| `GameControlsCollectionEnabled` | bool | true (records input events) |
| `VoiceClippingEnabled`, `VoiceClippingAssistantNames`, `VoiceCommandsActiveConfig` | | false / ["Medal"] / Vosk |
| `ICYMIEnabled`, `ICYMIEventSettings` | | auto-clip events |
| `PreferGameCapture`, `ForceWindowCapture`, `AdvancedWindowCapture`, `ExperimentalCapture`, `DetectAllGames`, `PassiveGameSwitchEnabled`, `ScreenCaptureEnabled` | bool | mixed |
| `MonitorDeviceName` | string | primary |
| `ClipSavedSoundAlerts` etc., `ClipSound`, `AudioNotificationVolume` | | sound alerts |

Electron-side extra keys (renderer-only, from `renderer-constants-settings.js`): `RecordingPreset`, `AutoCleanup*`, `StorageLimitGB`, `LaunchAutomatically`, `StartMinimized`, `AlwaysRunAdmin`, `DevelopmentMode`, `SDKMode`, `WindowsGameModeDisabled`, per-game `CustomGameSettings`.

## 7. What to keep vs. drop for the lightweight rebuild

**Keep (the actual product):**
1. Capture: DXGI Desktop Duplication for screen; window capture (DXGI/NvFBC/WGC); optional game-hook texture path later.
2. Encode: hardware H.264 (NVENC/QSV/AMF) or HEVC/AV1 via ffmpeg — Medal's scope.dll wraps the same encoders; a rebuild can just use ffmpeg's `h264_nvenc`/`hevc_nvenc`/`libx264` with the settings above.
3. Ring buffer of **encoded packets** (this is the key design decision — buffer compressed packets, not frames; export = remux, no re-encode). Implement as memory ring or disk chunk files.
4. Audio: WASAPI loopback (default device or per-process via `AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS`) + mic, mixed to AAC/Opus.
5. Actions: global hotkeys → clip/screenshot/session-toggle/bookmark; JSON-RPC or simple IPC between UI and recorder.
6. Outputs: MP4 (faststart) clips named per folder scheme; optional MKV continuous session.
7. Optional: webcam overlay (ffmpeg overlay or dshow→pipe), KBM overlay, input-event overlay for editor.

**Drop:** all `Desktop.Requests` backend calls (upload, user, settings sync, telemetry — Honeycomb/Sentry/OpenTelemetry), game DB/plugins/auto-clip event system (or stub `autoClipEvents` → `[]`), Vosk voice commands, WebRTC broadcast, VR/OpenVR tracking, per-game customization, Electron entirely (a tray app + settings window suffices — or keep Electron only as UI).

**Minimal viable architecture for the clone:**
- One process is enough: C#/.NET 8 (or Rust/C++) hosting FFmpeg (or Media Foundation) + a global-hotkey lib + a small local WebSocket/HTTP control API + tray UI.
- Pipeline: `screen capture (DXGI/WGC) → hardware encode → packet ring buffer → on hotkey: remux last N sec → .mp4`.
- Continuous mode: same encoder → fragmented MP4/MKV file.

## 8. Reference pointers into the decompiled source

| Topic | Location (Recorder.Shared.decompiled.cs) |
|---|---|
| IPC protocol, WS handlers | lines 548–700, 1170, 1507–2680, 1524–2141 |
| Handshake | 2523 |
| Input actions (clip/screenshot/…) | 71041–71338 |
| Hotkey settings model + default F8 | 4894–4956, 49600–49663 |
| Settings registry + defaults | 49381–49700+ |
| Encoder config (codec/fps/bitrate/res) | 44990–45179 |
| Output resolution calc | 44839 |
| Audio config (allPcAudio / splitByProcess) | 44318–44560 |
| ScopePipeline graph construction | 46571–47479 |
| PipelineConfig (sources/outputs/overlays) | 47479–47761 |
| ClipOutput ring buffer + Clip() + export | 66304–67026 |
| FullSessionOutput (mkv/mp4 session) | 67027–67300+ |
| ScreenshotExporter | 55323–55440 |
| EncoderMachine state machine | 50593–50920, states ~60950–62400 |
| Output modes & CalculateOutputModes | 46389, 61306 |
| Clip path generation | 52206–52249 |
| scope.dll P/Invoke wrapper | `ScopeSharp.dll` / `Medal.Scope.*` namespaces |

Electron side: `asar-extracted/main.min.js` (window/IPC/recorder spawn), `preload.min.js` (contextBridge `MedalIPC`), `overlay.min.js`+`chunks/overlay-renderer.js` (in-game overlay UI), `chunks/renderer-*.js` (settings/editor UI), `renderer-VideoEditor*.js` + `@get-wrecked/videoeditor` (clip editor).

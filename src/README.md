# ScreenClipper

Lightweight screen recorder + clipper (Medal.tv-style, no upload/social). WinForms app that drives ffmpeg: records the desktop to MKV, exports the last N seconds to MP4 via hotkey, takes screenshots.

## Requirements

- .NET 8 SDK (`net8.0-windows`)
- ffmpeg on PATH, or set the path in Settings, or the `SCREENCLIPPER_FFMPEG` env var

## Build & run

```sh
dotnet build src/ScreenClipper.csproj
dotnet run --project src/ScreenClipper.csproj
```

## Layout

| File | Role |
|---|---|
| `Program.cs` | Entry point |
| `MainForm.cs` | UI: Library / Settings / Record tabs, tray icon, hotkeys |
| `RecorderEngine.cs` | ffmpeg process orchestration (record, clip, screenshot) |
| `HotkeyManager.cs` | Global hotkeys via `RegisterHotKey` |
| `AppSettings.cs` | Settings POCO, JSON at `%APPDATA%\ScreenClipper\settings.json` |

## Output

Clips, session MKVs and screenshots go to `%USERPROFILE%\Videos\ScreenClipper\{Clips,Sessions,Screenshots}` (configurable).

Default hotkeys: Clip `F8`, Screenshot `F9`, Toggle recording `F10`.

using System.IO;

namespace ScreenClipper;

public class AppSettings
{
    /// <summary>
    /// FFmpeg executable. Resolution order: SCREENCLIPPER_FFMPEG env var,
    /// ffmpeg on PATH, newest Medal-bundled ffmpeg (if present), then "ffmpeg".
    /// </summary>
    public string FfmpegPath { get; set; } = ResolveDefaultFfmpegPath();

    private static string ResolveDefaultFfmpegPath()
    {
        var env = Environment.GetEnvironmentVariable("SCREENCLIPPER_FFMPEG");
        if (!string.IsNullOrWhiteSpace(env)) return env;

        // Bundled next to the app (release zip layout)
        var bundled = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        if (File.Exists(bundled)) return bundled;

        var onPath = FindOnPath("ffmpeg.exe");
        if (onPath != null) return onPath;

        var medalDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Medal");
        if (Directory.Exists(medalDir))
        {
            var medalFfmpeg = Directory.GetDirectories(medalDir, "recorder-*")
                .Select(d => Path.Combine(d, "ffmpeg7.exe"))
                .Where(File.Exists)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (medalFfmpeg != null) return medalFfmpeg;
        }

        return "ffmpeg";
    }

    private static string FindOnPath(string exeName)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv)) return null;
        foreach (var dir in pathEnv.Split(Path.PathSeparator))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), exeName);
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }
        return null;
    }

    public string ClipFolder { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "ScreenClipper");

    /// <summary>"native" or "WxH" e.g. "1920x1080". Capture region on primary monitor.</summary>
    public string Resolution { get; set; } = "native";

    public int Fps { get; set; } = 60;

    /// <summary>Video bitrate in Mbps for recording and clips.</summary>
    public int BitrateMbps { get; set; } = 20;

    /// <summary>auto | h264_nvenc | h264_qsv | h264_amf | h264_mf | libx264</summary>
    public string VideoCodec { get; set; } = "auto";

    /// <summary>Performance mode: "quality" | "balanced" | "performance"</summary>
    public string PerformanceMode { get; set; } = "balanced";

    public int ClipLengthSeconds { get; set; } = 30;

    public bool SystemAudioEnabled { get; set; } = true;

    /// <summary>Selected system audio device from DirectShow enumeration. Empty = auto-detect.</summary>
    public string AudioDevice { get; set; } = "";

    public bool MicEnabled { get; set; } = true;

    /// <summary>Selected microphone device from DirectShow enumeration.</summary>
    public string MicDevice { get; set; } = "";

    public string ClipHotkey { get; set; } = "F8";

    public string ScreenshotHotkey { get; set; } = "F9";

    public string ToggleRecordHotkey { get; set; } = "F10";

    /// <summary>Main window bounds. X/Y = -1 means "center on screen".</summary>
    public int WindowX { get; set; } = -1;
    public int WindowY { get; set; } = -1;
    public int WindowWidth { get; set; } = 1100;
    public int WindowHeight { get; set; } = 700;

    /// <summary>"left" | "right" = half-screen docked overlay; "free" = floating window.</summary>
    public string WindowDock { get; set; } = "right";

    public static string SettingsPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ScreenClipper", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var s = Newtonsoft.Json.JsonConvert.DeserializeObject<AppSettings>(File.ReadAllText(SettingsPath)) ?? new AppSettings();
                // Heal stale ffmpeg paths (e.g. Medal updated and moved its bundled ffmpeg)
                if (!string.IsNullOrWhiteSpace(s.FfmpegPath)
                    && s.FfmpegPath.Contains(Path.DirectorySeparatorChar)
                    && !File.Exists(s.FfmpegPath))
                {
                    s.FfmpegPath = ResolveDefaultFfmpegPath();
                }
                return s;
            }
        }
        catch { }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, Newtonsoft.Json.JsonConvert.SerializeObject(this, Newtonsoft.Json.Formatting.Indented));
        }
        catch { }
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ScreenClipper;

/// <summary>
/// Drives ffmpeg for session recording, clip export and screenshots.
/// Recording: gdigrab (GDI desktop) -> hw/sw h264 encoder -> matroska file.
/// Clip: re-encode the last N seconds of the current session file to mp4.
/// </summary>
public class RecorderEngine
{
    public AppSettings Settings { get; }

    private Process _recordProc;
    private DateTime _recordingStartedUtc;
    private string _sessionFile;
    private readonly object _lock = new();
    private readonly StringBuilder _stderr = new();
    private static readonly string[] CodecFallbackOrder = { "h264_nvenc", "h264_qsv", "h264_amf", "h264_mf", "libx264" };

    public bool IsRecording => _recordProc != null && !_recordProc.HasExited;
    public DateTime RecordingStartedUtc => IsRecording ? _recordingStartedUtc : DateTime.MinValue;
    public string SessionFile => _sessionFile;

    public event Action<string> Log;
    public event Action<bool> RecordingStateChanged;

    public RecorderEngine(AppSettings settings) => Settings = settings;

    private void Emit(string msg) => Log?.Invoke(msg);

    public static (int W, int H) GetCaptureSize(AppSettings s)
    {
        var b = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
        if (s.Resolution == "native") return (b.Width, b.Height);
        var parts = s.Resolution.Split('x');
        if (parts.Length == 2 && int.TryParse(parts[0], out int w) && int.TryParse(parts[1], out int h))
            return (Math.Min(w, b.Width), Math.Min(h, b.Height));
        return (1280, 720);
    }

    private IEnumerable<string> CodecCandidates()
    {
        if (Settings.VideoCodec == "auto")
        {
            // Try most likely hardware encoder first based on common GPUs
            // NVENC (NVIDIA) is most common, then QSV (Intel), then AMF (AMD)
            foreach (var c in CodecFallbackOrder) yield return c;
        }
        else
        {
            yield return Settings.VideoCodec;
        }
    }

    private string _detectBestEncoder()
    {
        // Quick test to find the best working encoder
        var candidates = CodecFallbackOrder.ToList();
        foreach (var codec in candidates)
        {
            try
            {
                var testArgs = new List<string>
                {
                    "-hide_banner", "-loglevel", "error", "-y",
                    "-f", "lavfi", "-i", "testsrc=duration=0.1:size=320x240:rate=1",
                    "-c:v", codec,
                    "-f", "null", "-"
                };

                var psi = new ProcessStartInfo
                {
                    FileName = Settings.FfmpegPath,
                    Arguments = string.Join(" ", testArgs.Select(Quote)),
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };

                using var p = Process.Start(psi);
                p.WaitForExit(2000);

                if (p.ExitCode == 0)
                {
                    Emit($"Best encoder detected: {codec}");
                    return codec;
                }
            }
            catch { }
        }
        return "libx264"; // fallback
    }

    private List<string> BuildRecordArgs(string codec, string outputPath, bool includeAudio = true)
    {
        var (w, h) = GetCaptureSize(Settings);
        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "warning", "-y",
            "-f", "gdigrab",
            "-framerate", Settings.Fps.ToString(),
            "-video_size", $"{w}x{h}",
            "-offset_x", "0", "-offset_y", "0",
            "-thread_queue_size", "512", // input option for gdigrab — must precede -i
            "-i", "desktop",
        };

        string resolvedSystemAudio = null;
        string resolvedMic = null;

        if (includeAudio)
        {
            // Get the audio device and use its AlternativeName for FFmpeg
            AudioDevice systemDevice = null;
            AudioDevice micDevice = null;

            if (Settings.SystemAudioEnabled)
            {
                if (string.IsNullOrWhiteSpace(Settings.AudioDevice))
                {
                    systemDevice = FindSystemAudioDevice(Settings.FfmpegPath);
                }
                else
                {
                    // Find the device by display name
                    var allDevices = ListAudioDevices(Settings.FfmpegPath);
                    systemDevice = allDevices.FirstOrDefault(d => d.DisplayName == Settings.AudioDevice);
                }
            }

            if (Settings.MicEnabled)
            {
                if (string.IsNullOrWhiteSpace(Settings.MicDevice))
                {
                    micDevice = FindMicrophoneDevice(Settings.FfmpegPath);
                }
                else
                {
                    var allDevices = ListAudioDevices(Settings.FfmpegPath);
                    micDevice = allDevices.FirstOrDefault(d => d.DisplayName == Settings.MicDevice);
                }
            }

            // Use AlternativeName for FFmpeg (this is what actually works)
            resolvedSystemAudio = systemDevice?.AlternativeName ?? systemDevice?.DisplayName;
            resolvedMic = micDevice?.AlternativeName ?? micDevice?.DisplayName;

            if (!string.IsNullOrEmpty(resolvedSystemAudio))
            {
                args.AddRange(new[] { "-f", "dshow", "-i", $"audio={resolvedSystemAudio}" });
                Emit($"System audio device: {systemDevice?.DisplayName ?? "unknown"} -> {resolvedSystemAudio}");
            }
            else if (Settings.SystemAudioEnabled)
                Emit("System audio: no suitable loopback device found, skipping");

            if (!string.IsNullOrEmpty(resolvedMic))
            {
                args.AddRange(new[] { "-f", "dshow", "-i", $"audio={resolvedMic}" });
                Emit($"Microphone device: {micDevice?.DisplayName ?? "unknown"} -> {resolvedMic}");
            }
        }

        // video - optimized for performance based on mode and hardware
        var performanceArgs = Settings.PerformanceMode switch
        {
            "quality" => codec switch
            {
                "h264_nvenc" => new[] { "-c:v", "h264_nvenc", "-preset", "p5", "-tune", "hq", "-rc", "vbr", "-b:v", $"{Settings.BitrateMbps}M", "-maxrate", $"{Settings.BitrateMbps + 5}M", "-bufsize", $"{Settings.BitrateMbps * 2}M" },
                "h264_qsv" => new[] { "-c:v", "h264_qsv", "-preset", "slow", "-b:v", $"{Settings.BitrateMbps}M", "-maxrate", $"{Settings.BitrateMbps + 5}M" },
                "h264_amf" => new[] { "-c:v", "h264_amf", "-quality", "quality", "-rc", "vbr_peak", "-b:v", $"{Settings.BitrateMbps}M", "-maxrate", $"{Settings.BitrateMbps + 5}M" },
                "h264_mf" => new[] { "-c:v", "h264_mf", "-b:v", $"{Settings.BitrateMbps}M" },
                _ => new[] { "-c:v", "libx264", "-preset", "slow", "-b:v", $"{Settings.BitrateMbps}M", "-maxrate", $"{Settings.BitrateMbps + 5}M", "-bufsize", $"{Settings.BitrateMbps * 2}M" },
            },
            "performance" => codec switch
            {
                "h264_nvenc" => new[] { "-c:v", "h264_nvenc", "-preset", "p1", "-tune", "ll", "-rc", "vbr", "-b:v", $"{Settings.BitrateMbps}M", "-maxrate", $"{Settings.BitrateMbps + 2}M", "-bufsize", $"{Settings.BitrateMbps * 2}M" },
                "h264_qsv" => new[] { "-c:v", "h264_qsv", "-preset", "fast", "-b:v", $"{Settings.BitrateMbps}M", "-maxrate", $"{Settings.BitrateMbps + 2}M" },
                "h264_amf" => new[] { "-c:v", "h264_amf", "-quality", "speed", "-rc", "vbr_peak", "-b:v", $"{Settings.BitrateMbps}M", "-maxrate", $"{Settings.BitrateMbps + 2}M" },
                "h264_mf" => new[] { "-c:v", "h264_mf", "-b:v", $"{Settings.BitrateMbps}M" },
                _ => new[] { "-c:v", "libx264", "-preset", "ultrafast", "-b:v", $"{Settings.BitrateMbps}M", "-maxrate", $"{Settings.BitrateMbps + 2}M", "-bufsize", $"{Settings.BitrateMbps * 2}M" },
            },
            _ => codec switch // balanced (default)
            {
                "h264_nvenc" => new[] { "-c:v", "h264_nvenc", "-preset", "p3", "-tune", "hq", "-rc", "vbr", "-b:v", $"{Settings.BitrateMbps}M", "-maxrate", $"{Settings.BitrateMbps + 3}M", "-bufsize", $"{Settings.BitrateMbps * 2}M" },
                "h264_qsv" => new[] { "-c:v", "h264_qsv", "-preset", "medium", "-b:v", $"{Settings.BitrateMbps}M", "-maxrate", $"{Settings.BitrateMbps + 3}M" },
                "h264_amf" => new[] { "-c:v", "h264_amf", "-quality", "balanced", "-rc", "vbr_peak", "-b:v", $"{Settings.BitrateMbps}M", "-maxrate", $"{Settings.BitrateMbps + 3}M" },
                "h264_mf" => new[] { "-c:v", "h264_mf", "-b:v", $"{Settings.BitrateMbps}M" },
                _ => new[] { "-c:v", "libx264", "-preset", "veryfast", "-b:v", $"{Settings.BitrateMbps}M", "-maxrate", $"{Settings.BitrateMbps + 3}M", "-bufsize", $"{Settings.BitrateMbps * 2}M" },
            },
        };
        args.AddRange(performanceArgs);
        args.AddRange(new[] { "-pix_fmt", "yuv420p", "-g", (Settings.Fps * 2).ToString(), "-bf", "0" });

        // audio: map every added input's audio (only if audio was included)
        if (includeAudio)
        {
            int audioInputs = 0;
            if (!string.IsNullOrEmpty(resolvedSystemAudio)) audioInputs++;
            if (!string.IsNullOrWhiteSpace(resolvedMic)) audioInputs++;

            for (int i = 0; i < audioInputs; i++)
            {
                args.AddRange(new[] { "-map", $"{i + 1}:a?", "-c:a", "aac", "-b:a", "192k", "-ar", "48000", "-ac", "2" });
            }

            Emit($"Audio inputs configured: {audioInputs}");
        }

        args.AddRange(new[] { "-f", "matroska", outputPath });
        return args;
    }

    /// <summary>Prefer a "Stereo Mix"-style loopback; fall back to first non-mic output device.</summary>
    public static AudioDevice FindSystemAudioDevice(string ffmpegPath = null)
        => FindSystemAudioDevice(ListAudioDevices(ffmpegPath));

    /// <summary>Same as above but reuses an already-enumerated device list (avoids re-spawning ffmpeg).</summary>
    public static AudioDevice FindSystemAudioDevice(List<AudioDevice> devices)
    {
        if (devices.Count == 0) return null;

        // Priority order for system audio (loopback) devices
        var priorityKeywords = new[]
        {
            "stereo mix",
            "what u hear",
            "wave out",
            "loopback",
            "cable output",
            "voicemeeter",
            "blackhole"
        };

        // Try to find loopback device by priority
        foreach (var keyword in priorityKeywords)
        {
            var device = devices.FirstOrDefault(d => d.DisplayName.Contains(keyword, StringComparison.OrdinalIgnoreCase));
            if (device != null) return device;
        }

        // Fall back to first device that doesn't look like a microphone
        return devices.FirstOrDefault(d => !d.DisplayName.Contains("microphone", StringComparison.OrdinalIgnoreCase)
                                        && !d.DisplayName.Contains("mic", StringComparison.OrdinalIgnoreCase)
                                        && !d.DisplayName.Contains("headset", StringComparison.OrdinalIgnoreCase))
            ?? devices.FirstOrDefault();
    }

    /// <summary>Find the best microphone device.</summary>
    public static AudioDevice FindMicrophoneDevice(string ffmpegPath = null)
        => FindMicrophoneDevice(ListAudioDevices(ffmpegPath));

    /// <summary>Same as above but reuses an already-enumerated device list.</summary>
    public static AudioDevice FindMicrophoneDevice(List<AudioDevice> devices)
    {
        if (devices.Count == 0) return null;

        // Priority order for microphone devices
        var priorityKeywords = new[]
        {
            "microphone",
            "mic",
            "headset",
            "headphone",
            "usb audio"
        };

        // Try to find microphone by priority
        foreach (var keyword in priorityKeywords)
        {
            var device = devices.FirstOrDefault(d => d.DisplayName.Contains(keyword, StringComparison.OrdinalIgnoreCase));
            if (device != null) return device;
        }

        // Fall back to first device
        return devices.FirstOrDefault();
    }

    /// <summary>Audio device info with display name and alternative name.</summary>
    public class AudioDevice
    {
        public string DisplayName { get; set; }
        public string AlternativeName { get; set; }
        public override string ToString() => DisplayName;
    }

    /// <summary>List all available DirectShow audio devices with improved parsing.</summary>
    public static List<AudioDevice> ListAudioDevices(string ffmpegPath = null)
    {
        var devices = new List<AudioDevice>();
        try
        {
            var path = ffmpegPath ?? new AppSettings().FfmpegPath;
            var psi = new ProcessStartInfo
            {
                FileName = path,
                Arguments = "-hide_banner -list_devices true -f dshow -i dummy",
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            if (proc == null) return devices;

            var output = proc.StandardError.ReadToEnd() + proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(5000);

            var lines = output.Split('\n');
            AudioDevice currentDevice = null;
            var seenNames = new HashSet<string>();

            foreach (var line in lines)
            {
                var trimmed = line.Trim();

                // Look for device name line: [dshow @ ...] "Device Name" (audio)
                if (trimmed.Contains("(audio)") && trimmed.Contains("\""))
                {
                    var start = trimmed.IndexOf('"');
                    var end = trimmed.LastIndexOf('"');
                    if (start >= 0 && end > start)
                    {
                        var displayName = trimmed.Substring(start + 1, end - start - 1).Trim();
                        if (!string.IsNullOrEmpty(displayName) && !seenNames.Contains(displayName))
                        {
                            seenNames.Add(displayName);
                            currentDevice = new AudioDevice { DisplayName = displayName };
                            devices.Add(currentDevice);
                        }
                    }
                }
                // Look for alternative name line: [dshow @ ...]   Alternative name "@device_..."
                else if (trimmed.Contains("Alternative name") && trimmed.Contains("\"") && currentDevice != null)
                {
                    var start = trimmed.IndexOf('"');
                    var end = trimmed.LastIndexOf('"');
                    if (start >= 0 && end > start)
                    {
                        currentDevice.AlternativeName = trimmed.Substring(start + 1, end - start - 1).Trim();
                    }
                }
            }

            // If no devices found with alternative names, try to use display names
            foreach (var device in devices)
            {
                if (string.IsNullOrEmpty(device.AlternativeName))
                {
                    device.AlternativeName = device.DisplayName;
                }
            }

            // Log all found devices for debugging
            System.Diagnostics.Debug.WriteLine($"Found {devices.Count} audio devices:");
            foreach (var device in devices)
            {
                System.Diagnostics.Debug.WriteLine($"  - {device.DisplayName} -> {device.AlternativeName}");
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error listing audio devices: {ex.Message}");
        }
        return devices;
    }

    public void StartRecording()
    {
        lock (_lock)
        {
            if (IsRecording) return;
            StopRecordingInternal();

            var dir = Path.Combine(Settings.ClipFolder, "Sessions");
            Directory.CreateDirectory(dir);
            _sessionFile = Path.Combine(dir, $"session-{DateTime.Now:yyyyMMdd-HHmmss}.mkv");

            // Run in background to not block UI
            _ = Task.Run(() =>
            {
                // Detect best encoder quickly if auto mode
                string bestCodec = Settings.VideoCodec;
                if (Settings.VideoCodec == "auto")
                {
                    bestCodec = _detectBestEncoder();
                }

                // Try with audio first, then without audio if it fails
                var attempts = new List<(string codec, bool includeAudio)>();
                attempts.Add((bestCodec, true));
                attempts.Add((bestCodec, false)); // fallback without audio

                // If best codec fails, try other fallbacks
                foreach (var codec in CodecFallbackOrder)
                {
                    if (codec != bestCodec)
                    {
                        attempts.Add((codec, true));
                        attempts.Add((codec, false));
                    }
                }

                foreach (var (codec, includeAudio) in attempts)
                {
                    var args = BuildRecordArgs(codec, _sessionFile, includeAudio);
                    Emit($"Starting recorder ({codec}, audio={includeAudio}): ffmpeg {string.Join(" ", args.Take(12))}...");
                    Emit($"Full args: {string.Join(" ", args.Select(Quote))}");
                    var psi = new ProcessStartInfo
                    {
                        FileName = Settings.FfmpegPath,
                        Arguments = string.Join(" ", args.Select(Quote)),
                        RedirectStandardError = true,
                        RedirectStandardOutput = true,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    };
                    try
                    {
                        var p = Process.Start(psi);
                        if (p == null) continue;
                        lock (_lock)
                        {
                            _recordProc = p;
                            _recordingStartedUtc = DateTime.UtcNow;
                            _stderr.Clear();
                            p.ErrorDataReceived += (_, e) => { if (e.Data != null) { lock (_stderr) { _stderr.AppendLine(e.Data); } } };
                            p.OutputDataReceived += (_, e) => { };
                            p.BeginErrorReadLine();
                            p.BeginOutputReadLine();
                        }

                        // Quick check - if it exits within 300ms, try next codec
                        Task.Delay(300).Wait();
                        if (p.HasExited)
                        {
                            var error = _stderr.ToString();
                            Emit($"Encoder {codec} (audio={includeAudio}) failed to start (exit {p.ExitCode}), trying fallback...");
                            if (!string.IsNullOrWhiteSpace(error))
                                Emit($"FFmpeg error: {error.Substring(0, Math.Min(300, error.Length))}");
                            lock (_lock) { _recordProc = null; }
                            continue;
                        }
                        Emit($"Recording -> {_sessionFile} (audio={includeAudio})");
                        RecordingStateChanged?.Invoke(true);
                        return;
                    }
                    catch (Exception ex)
                    {
                        Emit($"Failed to start ffmpeg with {codec}: {ex.Message}");
                    }
                }
                Emit("ERROR: no usable video encoder found");
                RecordingStateChanged?.Invoke(false);
            });
        }
    }

    public void StopRecording()
    {
        lock (_lock)
        {
            StopRecordingInternal();
            RecordingStateChanged?.Invoke(false);
        }
    }

    private void StopRecordingInternal()
    {
        var p = _recordProc;
        _recordProc = null;
        if (p is { HasExited: false })
        {
            try
            {
                // 'q' on stdin is not available (no stdin redirect); kill gracefully via close
                p.Kill(entireProcessTree: true);
                p.WaitForExit(3000);
            }
            catch { }
        }
        p?.Dispose();
        if (_sessionFile != null && File.Exists(_sessionFile))
        {
            var fi = new FileInfo(_sessionFile);
            Emit($"Session saved: {_sessionFile} ({fi.Length / 1024 / 1024} MB)");
        }
        _sessionFile = null;
    }

    /// <summary>Elapsed seconds of the current recording (approx, based on wall clock).</summary>
    public double ElapsedSeconds()
    {
        if (!IsRecording || _recordingStartedUtc == default) return 0;
        return Math.Max(0, (DateTime.UtcNow - _recordingStartedUtc).TotalSeconds - 1.0);
    }

    /// <summary>Export the last N seconds of the in-progress session to an mp4 clip.</summary>
    public async Task<string> SaveClipAsync(int lengthSeconds, string clipName = null)
    {
        string src = null;
        double elapsed = 0;
        lock (_lock)
        {
            if (!IsRecording || _sessionFile == null) { Emit("Cannot clip: not recording"); return null; }
            src = _sessionFile;
            elapsed = ElapsedSeconds();
        }
        if (elapsed < 3) { Emit("Not enough recording time to clip"); return null; }

        var clipsDir = Path.Combine(Settings.ClipFolder, "Clips");
        Directory.CreateDirectory(clipsDir);
        var outPath = Path.Combine(clipsDir,
            $"clip-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString()[..4]}.mp4");

        var start = Math.Max(0, elapsed - lengthSeconds);
        var dur = Math.Min(lengthSeconds, elapsed);

        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "warning", "-y",
            "-ss", start.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
            "-i", src,
            "-t", dur.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
        };

        // Use professional encoding settings for clips
        if (Settings.VideoCodec == "auto" || Settings.VideoCodec == "libx264")
        {
            args.AddRange(new[] { "-c:v", "libx264", "-preset", "slow", "-crf", "18", "-maxrate", $"{Settings.BitrateMbps + 10}M", "-bufsize", $"{Settings.BitrateMbps * 2}M" });
        }
        else
        {
            args.AddRange(new[] { "-c:v", Settings.VideoCodec });
            if (Settings.VideoCodec is "h264_nvenc" or "h264_qsv" or "h264_amf")
                args.AddRange(new[] { "-b:v", $"{Settings.BitrateMbps}M", "-maxrate", $"{Settings.BitrateMbps + 5}M" });
        }

        args.AddRange(new[] { "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "192k", "-ar", "48000", "-movflags", "+faststart", outPath });

        Emit($"Clipping last {dur:0.#}s -> {Path.GetFileName(outPath)}");
        var (code, err) = await RunFfmpeg(args);
        if (code == 0 && File.Exists(outPath) && new FileInfo(outPath).Length > 10000)
        {
            Emit($"Clip saved: {outPath}");
            return outPath;
        }
        Emit($"Clip failed (exit {code}): {Tail(err)}");
        try { if (File.Exists(outPath)) File.Delete(outPath); } catch { }
        return null;
    }

    public async Task<string> SaveScreenshotAsync()
    {
        var dir = Path.Combine(Settings.ClipFolder, "Screenshots");
        Directory.CreateDirectory(dir);
        var outPath = Path.Combine(dir, $"screenshot-{DateTime.Now:yyyyMMdd-HHmmss}.png");
        var (w, h) = GetCaptureSize(Settings);
        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "error", "-y",
            "-f", "gdigrab", "-video_size", $"{w}x{h}", "-i", "desktop",
            "-frames:v", "1", outPath
        };
        var (code, err) = await RunFfmpeg(args);
        if (code == 0 && File.Exists(outPath)) { Emit($"Screenshot saved: {outPath}"); return outPath; }
        Emit($"Screenshot failed: {Tail(err)}");
        return null;
    }

    private async Task<(int code, string stderr)> RunFfmpeg(List<string> args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Settings.FfmpegPath,
            Arguments = string.Join(" ", args.Select(Quote)),
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var p = Process.Start(psi)!;
        var errTask = p.StandardError.ReadToEndAsync();
        var outTask = p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync();
        return (p.ExitCode, await errTask + await outTask);
    }

    private static string Quote(string a) =>
        a.Contains(' ') || a.Contains('"') ? "\"" + a.Replace("\"", "\\\"") + "\"" : a;

    private static string Tail(string s)
    {
        var t = s.Trim();
        return t.Length > 400 ? t[^400..] : t;
    }

    public void Dispose() => StopRecording();
}

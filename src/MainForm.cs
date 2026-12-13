using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ScreenClipper;

public partial class MainForm : Form
{
    private readonly AppSettings _settings;
    private readonly RecorderEngine _recorder;
    private readonly NotifyIcon _tray;
    private readonly System.Windows.Forms.Timer _uiTimer;
    private readonly HotkeyManager _hotkeys;
    private ToolStripMenuItem _toggleItem;

    // Tabs
    private TabControl _tabControl;
    private TabPage _libraryTab, _settingsTab, _recordTab;

    // Library tab controls
    private ListView _libraryList;
    private Button _refreshLibraryBtn, _deleteSelectedBtn, _openFolderBtn, _playClipBtn;
    private Label _libraryStatus;
    private TextBox _logBox;
    private string _currentFilter = "All";
    private ImageList _libraryThumbnails;
    private int _libraryToken;

    // Settings tab controls
    private TextBox _ffmpegPathBox, _clipFolderBox;
    private ComboBox _resolutionCombo, _codecCombo, _fpsCombo, _bitrateCombo, _systemAudioCombo, _micCombo, _performanceCombo, _windowDockCombo;
    private NumericUpDown _clipLengthNum;
    private CheckBox _systemAudioCheck, _micCheck;
    private TextBox _clipHotkeyBox, _screenshotHotkeyBox, _toggleRecordHotkeyBox;
    private Button _saveSettingsBtn, _browseFfmpegBtn, _browseFolderBtn, _refreshAudioBtn;

    // Record tab controls
    private Button _startStopBtn, _clipBtn, _screenshotBtn;
    private Label _recordingStatus, _recordingTime;

    public MainForm()
    {
        _settings = AppSettings.Load();
        _recorder = new RecorderEngine(_settings);
        _recorder.Log += msg => Invoke(() => AddLog(msg));
        _recorder.RecordingStateChanged += isRecording => Invoke(() => UpdateRecordingUI(isRecording));

        _tray = new NotifyIcon();
        _uiTimer = new System.Windows.Forms.Timer { Interval = 1000, Enabled = true };
        _uiTimer.Tick += UpdateStatus;
        _hotkeys = new HotkeyManager(this);

        InitializeComponent();
        InitializeTray();
        RegisterHotkeys();
        LoadLibrary();
        UpdateRecordingUI(_recorder.IsRecording);
    }

    private void RegisterHotkeys()
    {
        _hotkeys.Clear();
        _hotkeys.Register(_settings.ClipHotkey, () => { SaveClip(null, null); });
        _hotkeys.Register(_settings.ScreenshotHotkey, () => { SaveScreenshot(null, null); });
        _hotkeys.Register(_settings.ToggleRecordHotkey, () => { ToggleRecording(null, null); });
    }

    private void InitializeComponent()
    {
        Text = "ScreenClipper";

        // Window placement: docked half-screen overlay or free-floating
        var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        if (_settings.WindowDock is "left" or "right")
        {
            var w = wa.Width / 2;
            Size = new Size(w, wa.Height);
            StartPosition = FormStartPosition.Manual;
            Location = new Point(_settings.WindowDock == "left" ? wa.Left : wa.Right - w, wa.Top);
        }
        else if (_settings.WindowX >= 0 && _settings.WindowY >= 0)
        {
            Size = new Size(_settings.WindowWidth, _settings.WindowHeight);
            var bounds = new Rectangle(_settings.WindowX, _settings.WindowY,
                _settings.WindowWidth, _settings.WindowHeight);
            if (Screen.AllScreens.Any(s => Rectangle.Intersect(s.WorkingArea, bounds) != Rectangle.Empty))
            {
                StartPosition = FormStartPosition.Manual;
                Location = new Point(_settings.WindowX, _settings.WindowY);
            }
            else
            {
                StartPosition = FormStartPosition.CenterScreen;
                Size = new Size(1100, 700);
            }
        }
        else
        {
            Size = new Size(1100, 700);
            StartPosition = FormStartPosition.CenterScreen;
        }

        // Main layout
        var mainPanel = new Panel { Dock = DockStyle.Fill };
        Controls.Add(mainPanel);

        // Tab control
        _tabControl = new TabControl { Dock = DockStyle.Fill, BackColor = Color.FromArgb(24, 30, 28) };
        mainPanel.Controls.Add(_tabControl);

        // Library tab
        _libraryTab = new TabPage("Library");
        _tabControl.TabPages.Add(_libraryTab);
        InitializeLibraryTab();

        // Settings tab
        _settingsTab = new TabPage("Settings");
        _tabControl.TabPages.Add(_settingsTab);
        InitializeSettingsTab();

        // Record tab
        _recordTab = new TabPage("Record");
        _tabControl.TabPages.Add(_recordTab);
        InitializeRecordTab();
    }

    private void InitializeLibraryTab()
    {
        // Use TableLayoutPanel for precise control
        var table = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            Padding = new Padding(10)
        };
        table.RowStyles.Add(new RowStyle(SizeType.Absolute, 40)); // Toolbar
        table.RowStyles.Add(new RowStyle(SizeType.Percent, 100));   // List (fills space)
        table.RowStyles.Add(new RowStyle(SizeType.Absolute, 100));  // Log box
        table.RowStyles.Add(new RowStyle(SizeType.Absolute, 25));   // Status bar

        var content = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(14, 22, 19) };
        _libraryTab.Controls.Add(content);
        var banner = new CloudPanel(0, 1337) { Dock = DockStyle.Top, Height = 84, Title = "Library" };
        _libraryTab.Controls.Add(banner);
        content.Controls.Add(table);
        table.BackColor = content.BackColor;

        // Row 0: Toolbar
        var toolbar = new Panel { Dock = DockStyle.Fill, BackColor = content.BackColor };
        table.Controls.Add(toolbar, 0, 0);

        var filterCombo = new ComboBox { Width = 100, Left = 10, Top = 10 };
        filterCombo.Items.AddRange(new[] { "All", "Clips", "Sessions", "Screenshots" });
        filterCombo.SelectedIndex = 0;
        filterCombo.SelectedIndexChanged += (s, e) => { _currentFilter = filterCombo.SelectedItem.ToString(); LoadLibrary(); };
        toolbar.Controls.Add(filterCombo);

        _refreshLibraryBtn = new Button { Text = "Refresh", Width = 80, Left = 120, Top = 10 };
        _refreshLibraryBtn.Click += (s, e) => LoadLibrary();
        toolbar.Controls.Add(_refreshLibraryBtn);

        _deleteSelectedBtn = new Button { Text = "Delete Selected", Width = 120, Left = 210, Top = 10 };
        _deleteSelectedBtn.Click += DeleteSelected;
        toolbar.Controls.Add(_deleteSelectedBtn);

        _openFolderBtn = new Button { Text = "Open Folder", Width = 100, Left = 340, Top = 10 };
        _openFolderBtn.Click += OpenClipFolder;
        toolbar.Controls.Add(_openFolderBtn);

        _playClipBtn = new Button { Text = "Play", Width = 80, Left = 450, Top = 10 };
        _playClipBtn.Click += PlaySelected;
        toolbar.Controls.Add(_playClipBtn);

        // Row 1: library list + preview pane
        _libraryThumbnails = new ImageList
        {
            ImageSize = new Size(120, 90),
            ColorDepth = ColorDepth.Depth32Bit
        };

        _libraryList = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.LargeIcon,
            LargeImageList = _libraryThumbnails,
            CheckBoxes = true,
            FullRowSelect = true,
            GridLines = false,
            BackColor = Color.FromArgb(18, 24, 22),
            ForeColor = Color.Gainsboro
        };
        _libraryList.DoubleClick += PlaySelected;
        table.Controls.Add(_libraryList, 0, 1);

        // Add context menu for operations
        var contextMenu = new ContextMenuStrip();
        contextMenu.Items.Add("Play", null, PlaySelected);
        contextMenu.Items.Add("Delete Selected", null, DeleteSelected);
        contextMenu.Items.Add(new ToolStripSeparator());
        contextMenu.Items.Add("Open Folder", null, OpenClipFolder);
        _libraryList.ContextMenuStrip = contextMenu;

        // Row 2: Log box
        _logBox = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            BackColor = Color.Black,
            ForeColor = Color.Lime,
            Font = new Font("Consolas", 9)
        };
        table.Controls.Add(_logBox, 0, 2);

        // Row 3: Status bar
        _libraryStatus = new Label { Dock = DockStyle.Fill, Text = "Ready", TextAlign = ContentAlignment.MiddleLeft, ForeColor = Color.Gainsboro };
        table.Controls.Add(_libraryStatus, 0, 3);

        ApplyDarkTheme(table);
    }

    /// <summary>Flatten buttons/checkboxes onto the dark theme instead of default gray.</summary>
    private static void ApplyDarkTheme(Control root)
    {
        foreach (Control c in root.Controls)
        {
            if (c is Button b)
            {
                b.FlatStyle = FlatStyle.Flat;
                b.FlatAppearance.BorderSize = 0;
                b.BackColor = Color.FromArgb(52, 64, 58);
                b.ForeColor = Color.Gainsboro;
            }
            else if (c is CheckBox cb)
            {
                cb.FlatStyle = FlatStyle.Flat;
                cb.FlatAppearance.BorderSize = 0;
            }
            ApplyDarkTheme(c);
        }
    }

    private static TableLayoutPanel NewSettingsGrid()
    {
        var t = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 3,
            Padding = new Padding(8, 8, 8, 8)
        };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 140));
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 64));
        return t;
    }

    private static void AddHeaderRow(TableLayoutPanel t, string text)
    {
        var row = t.RowCount++;
        t.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        t.Controls.Add(new Label
        {
            Text = text,
            Dock = DockStyle.Fill,
            Font = new Font(t.Font, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Color.White,
            Margin = new Padding(0, 8, 0, 2)
        }, 0, row);
        t.SetColumnSpan(t.Controls[t.Controls.Count - 1], 3);
    }

    private static void AddSettingRow(TableLayoutPanel t, string label, Control control, Control extra = null)
    {
        var row = t.RowCount++;
        t.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        var margin = new Padding(4, 5, 4, 5);
        t.Controls.Add(new Label
        {
            Text = label,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Color.Gainsboro,
            Margin = margin
        }, 0, row);
        control.Dock = DockStyle.Fill;
        control.Margin = margin;
        t.Controls.Add(control, 1, row);
        if (extra != null)
        {
            extra.Dock = DockStyle.Fill;
            extra.Margin = margin;
            t.Controls.Add(extra, 2, row);
        }
    }

    private void InitializeSettingsTab()
    {
        // Three-column layout: settings | save button | settings
        var table = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 1,
            Padding = new Padding(10)
        };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 47));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 90));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 47));

        var content = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(13, 17, 15) };
        _settingsTab.Controls.Add(content);
        var banner = new CloudPanel(2, 2311) { Dock = DockStyle.Top, Height = 84, Title = "Settings" };
        _settingsTab.Controls.Add(banner);
        content.Controls.Add(table);
        table.BackColor = content.BackColor;

        var leftPanel = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = content.BackColor };
        var rightPanel = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = content.BackColor };
        table.Controls.Add(leftPanel, 0, 0);
        table.Controls.Add(rightPanel, 2, 0);

        var mid = new Panel { Dock = DockStyle.Fill, BackColor = content.BackColor };
        _saveSettingsBtn = new Button { Text = "Save\nSettings", Width = 76, Height = 40 };
        _saveSettingsBtn.Click += SaveSettings;
        mid.Controls.Add(_saveSettingsBtn);
        mid.Resize += (s, e) =>
        {
            _saveSettingsBtn.Left = Math.Max(0, (mid.Width - _saveSettingsBtn.Width) / 2);
            _saveSettingsBtn.Top = Math.Max(0, mid.Height - _saveSettingsBtn.Height - 16);
        };
        table.Controls.Add(mid, 1, 0);

        // ---- Left column: FFmpeg + Recording + Window ----
        var left = NewSettingsGrid();
        leftPanel.Controls.Add(left);

        AddHeaderRow(left, "FFmpeg");
        _ffmpegPathBox = new TextBox();
        _browseFfmpegBtn = new Button { Text = "..." };
        _browseFfmpegBtn.Click += BrowseFfmpeg;
        AddSettingRow(left, "FFmpeg Path:", _ffmpegPathBox, _browseFfmpegBtn);

        AddHeaderRow(left, "Recording");
        _clipFolderBox = new TextBox();
        _browseFolderBtn = new Button { Text = "..." };
        _browseFolderBtn.Click += BrowseFolder;
        AddSettingRow(left, "Clip Folder:", _clipFolderBox, _browseFolderBtn);

        _resolutionCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        _resolutionCombo.Items.AddRange(new[] { "native", "1920x1080", "1280x720", "3840x2160" });
        AddSettingRow(left, "Resolution:", _resolutionCombo);

        _fpsCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        _fpsCombo.Items.AddRange(new[] { "30", "60", "120" });
        AddSettingRow(left, "FPS:", _fpsCombo);

        _bitrateCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        _bitrateCombo.Items.AddRange(new[] { "10", "20", "40", "60", "80", "120" });
        AddSettingRow(left, "Bitrate (Mbps):", _bitrateCombo);

        _codecCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        _codecCombo.Items.AddRange(new[] { "auto", "h264_nvenc", "h264_qsv", "h264_amf", "h264_mf", "libx264" });
        AddSettingRow(left, "Video Codec:", _codecCombo);

        _performanceCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        _performanceCombo.Items.AddRange(new[] { "quality", "balanced", "performance" });
        AddSettingRow(left, "Performance:", _performanceCombo);

        _clipLengthNum = new NumericUpDown { Minimum = 5, Maximum = 600 };
        AddSettingRow(left, "Clip Length (sec):", _clipLengthNum);

        AddHeaderRow(left, "Window");
        _windowDockCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        _windowDockCombo.Items.AddRange(new[] { "Right half", "Left half", "Free" });
        AddSettingRow(left, "Dock:", _windowDockCombo);

        // ---- Right column: Audio + Hotkeys ----
        var right = NewSettingsGrid();
        rightPanel.Controls.Add(right);

        AddHeaderRow(right, "Audio");
        _systemAudioCheck = new CheckBox { Text = "Enabled", ForeColor = Color.Gainsboro };
        AddSettingRow(right, "System Audio:", _systemAudioCheck);

        _systemAudioCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        _systemAudioCombo.DisplayMember = "DisplayName";
        _systemAudioCombo.ValueMember = "AlternativeName";
        _refreshAudioBtn = new Button { Text = "Refresh" };
        _refreshAudioBtn.Click += RefreshAudioDevices;
        AddSettingRow(right, "System Device:", _systemAudioCombo, _refreshAudioBtn);

        _micCheck = new CheckBox { Text = "Enabled", ForeColor = Color.Gainsboro };
        AddSettingRow(right, "Microphone:", _micCheck);

        _micCombo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        _micCombo.DisplayMember = "DisplayName";
        _micCombo.ValueMember = "AlternativeName";
        AddSettingRow(right, "Mic Device:", _micCombo);

        AddHeaderRow(right, "Hotkeys");
        _clipHotkeyBox = new TextBox();
        AddSettingRow(right, "Clip:", _clipHotkeyBox);
        _screenshotHotkeyBox = new TextBox();
        AddSettingRow(right, "Screenshot:", _screenshotHotkeyBox);
        _toggleRecordHotkeyBox = new TextBox();
        AddSettingRow(right, "Toggle Record:", _toggleRecordHotkeyBox);

        // Load current settings
        LoadSettings();
        ApplyDarkTheme(table);
    }

    private void InitializeRecordTab()
    {
        var panel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(20), BackColor = Color.FromArgb(26, 18, 18) };
        _recordTab.Controls.Add(panel);
        var banner = new CloudPanel(1, 3299) { Dock = DockStyle.Top, Height = 84, Title = "Record" };
        _recordTab.Controls.Add(banner);

        // Status section
        var statusGroup = new GroupBox { Text = "Recording Status", Dock = DockStyle.Top, Height = 150, BackColor = Color.FromArgb(24, 30, 28), ForeColor = Color.Gainsboro };
        panel.Controls.Add(statusGroup);

        _recordingStatus = new Label { Text = "Status: Idle", Left = 20, Top = 30, Font = new Font("Segoe UI", 12, FontStyle.Bold), ForeColor = Color.Gainsboro };
        statusGroup.Controls.Add(_recordingStatus);

        _recordingTime = new Label { Text = "Time: 00:00", Left = 20, Top = 60, Font = new Font("Segoe UI", 10), ForeColor = Color.Gainsboro };
        statusGroup.Controls.Add(_recordingTime);

        // Controls section
        var controlsGroup = new GroupBox { Text = "Controls", Dock = DockStyle.Top, Height = 200, BackColor = Color.FromArgb(24, 30, 28), ForeColor = Color.Gainsboro };
        panel.Controls.Add(controlsGroup);

        _startStopBtn = new Button { Text = "Start Recording", Left = 20, Top = 30, Width = 150, Height = 40, Font = new Font("Segoe UI", 10, FontStyle.Bold) };
        _startStopBtn.Click += ToggleRecording;
        controlsGroup.Controls.Add(_startStopBtn);

        _clipBtn = new Button { Text = "Save Clip (Last 30s)", Left = 20, Top = 90, Width = 200, Height = 35 };
        _clipBtn.Click += SaveClip;
        controlsGroup.Controls.Add(_clipBtn);

        _screenshotBtn = new Button { Text = "Take Screenshot", Left = 240, Top = 90, Width = 150, Height = 35 };
        _screenshotBtn.Click += SaveScreenshot;
        controlsGroup.Controls.Add(_screenshotBtn);

        // Info section
        var infoGroup = new GroupBox { Text = "Info", Dock = DockStyle.Fill, BackColor = Color.FromArgb(24, 30, 28), ForeColor = Color.Gainsboro };
        panel.Controls.Add(infoGroup);

        var infoLabel = new Label
        {
            ForeColor = Color.Gainsboro,
            Text = "Hotkeys:\n" +
                   $"• Clip: {_settings.ClipHotkey}\n" +
                   $"• Screenshot: {_settings.ScreenshotHotkey}\n" +
                   $"• Toggle Record: {_settings.ToggleRecordHotkey}\n\n" +
                   "Clips are saved to: " + _settings.ClipFolder + "\\Clips\n" +
                   "Sessions are saved to: " + _settings.ClipFolder + "\\Sessions",
            Left = 20,
            Top = 20,
            AutoSize = true
        };
        infoGroup.Controls.Add(infoLabel);
        ApplyDarkTheme(panel);
    }

    private void InitializeTray()
    {
        _tray.Icon = SystemIcons.Application;
        _tray.Text = "ScreenClipper";
        _tray.Visible = true;

        var menu = new ContextMenuStrip();
        _toggleItem = new ToolStripMenuItem("Start Recording");
        _toggleItem.Click += (s, e) => ToggleRecording(s, e);
        menu.Items.Add(_toggleItem);
        menu.Items.Add(new ToolStripMenuItem("Clip (Last 30s)", null, (s, e) => SaveClip(s, e)));
        menu.Items.Add(new ToolStripMenuItem("Screenshot", null, (s, e) => SaveScreenshot(s, e)));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Show Window", null, (s, e) => Show()));
        menu.Items.Add(new ToolStripMenuItem("Settings", null, (s, e) => _tabControl.SelectedTab = _settingsTab));
        menu.Items.Add(new ToolStripMenuItem("Open Clip Folder", null, OpenClipFolder));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Exit", null, (s, e) => Application.Exit()));
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (s, e) => Show();
    }

    private void LoadLibrary()
    {
        var token = ++_libraryToken;
        _libraryList.Items.Clear();
        _libraryThumbnails.Images.Clear();
        var clipFolder = _settings.ClipFolder;

        try
        {
            var items = new List<(string name, string type, long size, DateTime date, string path)>();

            // Load clips
            if (_currentFilter == "All" || _currentFilter == "Clips")
            {
                var clipsDir = Path.Combine(clipFolder, "Clips");
                if (Directory.Exists(clipsDir))
                {
                    foreach (var file in Directory.GetFiles(clipsDir, "*.mp4", SearchOption.AllDirectories))
                    {
                        var fi = new FileInfo(file);
                        items.Add((Path.GetFileName(file), "Clip", fi.Length, fi.LastWriteTime, file));
                    }
                }
            }

            // Load sessions
            if (_currentFilter == "All" || _currentFilter == "Sessions")
            {
                var sessionsDir = Path.Combine(clipFolder, "Sessions");
                if (Directory.Exists(sessionsDir))
                {
                    foreach (var file in Directory.GetFiles(sessionsDir, "*.mkv", SearchOption.AllDirectories))
                    {
                        var fi = new FileInfo(file);
                        items.Add((Path.GetFileName(file), "Session", fi.Length, fi.LastWriteTime, file));
                    }
                }
            }

            // Load screenshots
            if (_currentFilter == "All" || _currentFilter == "Screenshots")
            {
                var screenshotsDir = Path.Combine(clipFolder, "Screenshots");
                if (Directory.Exists(screenshotsDir))
                {
                    foreach (var file in Directory.GetFiles(screenshotsDir, "*.png", SearchOption.AllDirectories))
                    {
                        var fi = new FileInfo(file);
                        items.Add((Path.GetFileName(file), "Screenshot", fi.Length, fi.LastWriteTime, file));
                    }
                }
            }

            // Sort by date descending
            items = items.OrderByDescending(x => x.date).ToList();

            var pending = new List<(ListViewItem item, string path, string type)>();
            foreach (var item in items)
            {
                var listItem = new ListViewItem(item.name)
                {
                    Tag = item.path,
                    ImageIndex = _libraryThumbnails.Images.Count,
                    Checked = false
                };
                listItem.SubItems.Add(item.type);
                listItem.SubItems.Add($"{item.size / 1024 / 1024} MB");
                listItem.SubItems.Add(item.date.ToString("yyyy-MM-dd HH:mm:ss"));
                listItem.SubItems.Add(item.path);

                _libraryThumbnails.Images.Add(CreatePlaceholderImage(item.type));
                _libraryList.Items.Add(listItem);
                pending.Add((listItem, item.path, item.type));
            }

            _libraryStatus.Text = $"Found {items.Count} items";

            // Thumbnails spawn ffmpeg/ffprobe per file — generate off the UI thread
            _ = Task.Run(() =>
            {
                foreach (var (listItem, path, type) in pending)
                {
                    Image thumb = null;
                    try
                    {
                        thumb = type == "Screenshot" ? LoadImageThumbnail(path) : GenerateVideoThumbnail(path);
                    }
                    catch { }
                    var img = thumb ?? CreatePlaceholderImage(type);
                    try
                    {
                        Invoke(() =>
                        {
                            if (token != _libraryToken || IsDisposed || listItem.ListView != _libraryList)
                            {
                                img.Dispose();
                                return;
                            }
                            var idx = _libraryThumbnails.Images.Count;
                            _libraryThumbnails.Images.Add(img);
                            listItem.ImageIndex = idx;
                        });
                    }
                    catch { img.Dispose(); }
                }
            });
        }
        catch (Exception ex)
        {
            _libraryStatus.Text = $"Error loading library: {ex.Message}";
        }
    }

    private string GetPreviewTimestamp(string videoPath)
    {
        try
        {
            var ffmpegDir = Path.GetDirectoryName(_settings.FfmpegPath);
            var ffprobe = ffmpegDir != null && File.Exists(Path.Combine(ffmpegDir, "ffprobe.exe"))
                ? Path.Combine(ffmpegDir, "ffprobe.exe")
                : "ffprobe";
            var psi = new ProcessStartInfo
            {
                FileName = ffprobe,
                Arguments = $"-v error -show_entries format=duration -of csv=p=0 \"{videoPath}\"",
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p == null) return "1";
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            if (double.TryParse(output.Trim(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var dur) && dur > 4)
                return (dur * 0.25).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        }
        catch { }
        return "1";
    }

    private Image GenerateVideoThumbnail(string videoPath)
    {
        try
        {
            // Use ffmpeg to extract a frame from the video
            var tempFile = Path.Combine(Path.GetTempPath(), $"thumb_{Guid.NewGuid()}.jpg");
            var args = new List<string>
            {
                "-hide_banner", "-loglevel", "error", "-y",
                "-ss", GetPreviewTimestamp(videoPath),
                "-i", videoPath,
                "-frames:v", "1",
                "-vf", "scale=120:90:force_original_aspect_ratio=decrease,pad=120:90:(ow-iw)/2:(oh-ih)/2",
                tempFile
            };

            var psi = new ProcessStartInfo
            {
                FileName = _settings.FfmpegPath,
                Arguments = string.Join(" ", args.Select(Quote)),
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            using var p = Process.Start(psi);
            p.WaitForExit(3000);

            if (File.Exists(tempFile) && new FileInfo(tempFile).Length > 1000)
            {
                var img = Image.FromFile(tempFile);
                File.Delete(tempFile);
                return img;
            }
            else if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
        catch (Exception ex)
        {
            AddLog($"Thumbnail generation failed for {Path.GetFileName(videoPath)}: {ex.Message}");
        }
        return null;
    }

    private Image LoadImageThumbnail(string imagePath)
    {
        try
        {
            var img = Image.FromFile(imagePath);
            // Resize to thumbnail size
            var thumb = new Bitmap(120, 90);
            using (var g = Graphics.FromImage(thumb))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.DrawImage(img, 0, 0, 120, 90);
            }
            img.Dispose();
            return thumb;
        }
        catch { }
        return null;
    }

    private Image CreatePlaceholderImage(string type)
    {
        var bmp = new Bitmap(120, 90);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(60, 60, 60));
            g.DrawString(type, new Font("Segoe UI", 12, FontStyle.Bold), Brushes.White, 10, 40);
        }
        return bmp;
    }

    private void LoadSettings()
    {
        _ffmpegPathBox.Text = _settings.FfmpegPath;
        _clipFolderBox.Text = _settings.ClipFolder;
        _resolutionCombo.Text = _settings.Resolution;
        _fpsCombo.Text = _settings.Fps.ToString();
        _bitrateCombo.Text = _settings.BitrateMbps.ToString();
        _codecCombo.Text = _settings.VideoCodec;
        _performanceCombo.Text = _settings.PerformanceMode;
        _clipLengthNum.Value = _settings.ClipLengthSeconds;
        _clipHotkeyBox.Text = _settings.ClipHotkey;
        _screenshotHotkeyBox.Text = _settings.ScreenshotHotkey;
        _toggleRecordHotkeyBox.Text = _settings.ToggleRecordHotkey;
        _windowDockCombo.Text = _settings.WindowDock switch
        {
            "left" => "Left half",
            "right" => "Right half",
            _ => "Free"
        };

        // Audio devices are enumerated off the UI thread (spawns ffmpeg)
        RefreshAudioDevices(null, null);
    }

    private void SaveSettings(object sender, EventArgs e)
    {
        _settings.FfmpegPath = _ffmpegPathBox.Text;
        _settings.ClipFolder = _clipFolderBox.Text;
        _settings.Resolution = _resolutionCombo.Text;
        _settings.Fps = int.Parse(_fpsCombo.Text);
        _settings.BitrateMbps = int.Parse(_bitrateCombo.Text);
        _settings.VideoCodec = _codecCombo.Text;
        _settings.PerformanceMode = _performanceCombo.Text;
        _settings.ClipLengthSeconds = (int)_clipLengthNum.Value;
        _settings.SystemAudioEnabled = _systemAudioCheck.Checked && _systemAudioCombo.Items.Count > 0;
        _settings.AudioDevice = (_systemAudioCombo.SelectedItem as RecorderEngine.AudioDevice)?.DisplayName ?? "";
        _settings.MicEnabled = _micCheck.Checked && _micCombo.Items.Count > 0;
        _settings.MicDevice = (_micCombo.SelectedItem as RecorderEngine.AudioDevice)?.DisplayName ?? "";
        _settings.ClipHotkey = _clipHotkeyBox.Text;
        _settings.ScreenshotHotkey = _screenshotHotkeyBox.Text;
        _settings.ToggleRecordHotkey = _toggleRecordHotkeyBox.Text;
        _settings.WindowDock = _windowDockCombo.Text switch
        {
            "Left half" => "left",
            "Right half" => "right",
            _ => "free"
        };
        _settings.Save();
        RegisterHotkeys();
        MessageBox.Show("Settings saved!", "ScreenClipper", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private bool _audioDefaultsApplied;

    private void RefreshAudioDevices(object sender, EventArgs e)
    {
        if (_refreshAudioBtn != null) _refreshAudioBtn.Enabled = false;
        var ffmpeg = _settings.FfmpegPath;
        _ = Task.Run(() =>
        {
            List<RecorderEngine.AudioDevice> devices = null;
            try { devices = RecorderEngine.ListAudioDevices(ffmpeg); } catch { }
            try
            {
                BeginInvoke(new Action(() =>
                    PopulateAudioDevices(devices ?? new List<RecorderEngine.AudioDevice>())));
            }
            catch { }
        });
    }

    private void PopulateAudioDevices(List<RecorderEngine.AudioDevice> devices)
    {
        if (_refreshAudioBtn != null) _refreshAudioBtn.Enabled = true;

        var prevSys = (_systemAudioCombo.SelectedItem as RecorderEngine.AudioDevice)?.DisplayName;
        var prevMic = (_micCombo.SelectedItem as RecorderEngine.AudioDevice)?.DisplayName;

        _systemAudioCombo.Items.Clear();
        _micCombo.Items.Clear();
        foreach (var device in devices)
        {
            _systemAudioCombo.Items.Add(device);
            _micCombo.Items.Add(device);
        }

        // Keep the current selection across refreshes; on first load prefer saved settings
        SelectDeviceByName(_systemAudioCombo, _audioDefaultsApplied ? prevSys : _settings.AudioDevice);
        SelectDeviceByName(_micCombo, _audioDefaultsApplied ? prevMic : _settings.MicDevice);

        if (_systemAudioCombo.SelectedIndex < 0 && devices.Count > 0)
            SelectDeviceByName(_systemAudioCombo, RecorderEngine.FindSystemAudioDevice(devices)?.DisplayName);
        if (_micCombo.SelectedIndex < 0 && devices.Count > 0)
            SelectDeviceByName(_micCombo, RecorderEngine.FindMicrophoneDevice(devices)?.DisplayName);

        if (_systemAudioCombo.SelectedIndex < 0 && _systemAudioCombo.Items.Count > 0)
            _systemAudioCombo.SelectedIndex = 0;
        if (_micCombo.SelectedIndex < 0 && _micCombo.Items.Count > 0)
            _micCombo.SelectedIndex = 0;

        if (!_audioDefaultsApplied)
        {
            _audioDefaultsApplied = true;
            _systemAudioCheck.Checked = _settings.SystemAudioEnabled && _systemAudioCombo.Items.Count > 0;
            _micCheck.Checked = _settings.MicEnabled && _micCombo.Items.Count > 0;
        }

        AddLog($"Found {devices.Count} audio devices");
    }

    private static void SelectDeviceByName(ComboBox combo, string displayName)
    {
        if (string.IsNullOrEmpty(displayName)) return;
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is RecorderEngine.AudioDevice dev && dev.DisplayName == displayName)
            {
                combo.SelectedIndex = i;
                return;
            }
        }
    }

    private void BrowseFfmpeg(object sender, EventArgs e)
    {
        using var dlg = new OpenFileDialog { Filter = "FFmpeg|ffmpeg.exe|All files|*.*" };
        if (dlg.ShowDialog() == DialogResult.OK) _ffmpegPathBox.Text = dlg.FileName;
    }

    private void BrowseFolder(object sender, EventArgs e)
    {
        using var dlg = new FolderBrowserDialog { SelectedPath = _clipFolderBox.Text };
        if (dlg.ShowDialog() == DialogResult.OK) _clipFolderBox.Text = dlg.SelectedPath;
    }

    private void UpdateRecordingUI(bool isRecording)
    {
        _startStopBtn.Text = isRecording ? "Stop Recording" : "Start Recording";
        _startStopBtn.BackColor = isRecording ? Color.Red : SystemColors.Control;
        _recordingStatus.Text = isRecording ? "Status: Recording" : "Status: Idle";
        _recordingStatus.ForeColor = isRecording ? Color.LightGreen : Color.Gainsboro;
        _clipBtn.Enabled = isRecording;
        _toggleItem.Text = isRecording ? "Stop Recording" : "Start Recording";
        _tray.Text = isRecording ? "Recording..." : "ScreenClipper";
        AddLog(isRecording ? "Recording started" : "Recording stopped");
    }

    private void UpdateStatus(object sender, EventArgs e)
    {
        if (_recorder.IsRecording)
        {
            var elapsed = (int)_recorder.ElapsedSeconds();
            _recordingTime.Text = $"Time: {elapsed / 60:D2}:{elapsed % 60:D2}";
        }
        else
        {
            _recordingTime.Text = "Time: 00:00";
        }
    }

    private void ToggleRecording(object sender, EventArgs e)
    {
        if (_recorder.IsRecording)
        {
            _recorder.StopRecording();
        }
        else
        {
            // Show starting status immediately and disable button
            _recordingStatus.Text = "Status: Starting...";
            _recordingStatus.ForeColor = Color.Orange;
            _startStopBtn.Enabled = false;
            AddLog("Starting recording...");

            // Start recording in background
            _ = Task.Run(() =>
            {
                try
                {
                    _recorder.StartRecording();
                }
                catch (Exception ex)
                {
                    Invoke(() =>
                    {
                        AddLog($"Recording failed: {ex.Message}");
                        _recordingStatus.Text = "Status: Error";
                        _recordingStatus.ForeColor = Color.Red;
                        _startStopBtn.Enabled = true;
                    });
                }
            });

            // Re-enable button after a short delay (recording state will update via event)
            Task.Delay(2000).ContinueWith(_ =>
            {
                Invoke(() => _startStopBtn.Enabled = true);
            });
        }
    }

    private void SaveClip(object sender, EventArgs e)
    {
        // Disable button during operation
        _clipBtn.Enabled = false;
        _ = Task.Run(async () =>
        {
            try
            {
                var path = await _recorder.SaveClipAsync(_settings.ClipLengthSeconds);
                if (path != null)
                {
                    Invoke(() =>
                    {
                        MessageBox.Show($"Clip saved: {path}", "ScreenClipper", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        LoadLibrary();
                    });
                }
                else
                {
                    Invoke(() => MessageBox.Show("Clip failed (check log, ensure recording is active)", "ScreenClipper", MessageBoxButtons.OK, MessageBoxIcon.Warning));
                }
            }
            finally
            {
                Invoke(() => _clipBtn.Enabled = _recorder.IsRecording);
            }
        });
    }

    private void SaveScreenshot(object sender, EventArgs e)
    {
        // Disable button during operation
        _screenshotBtn.Enabled = false;
        _ = Task.Run(async () =>
        {
            try
            {
                var path = await _recorder.SaveScreenshotAsync();
                if (path != null)
                {
                    Invoke(() =>
                    {
                        MessageBox.Show($"Screenshot saved: {path}", "ScreenClipper", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        LoadLibrary();
                    });
                }
                else
                {
                    Invoke(() => MessageBox.Show("Screenshot failed", "ScreenClipper", MessageBoxButtons.OK, MessageBoxIcon.Warning));
                }
            }
            finally
            {
                Invoke(() => _screenshotBtn.Enabled = true);
            }
        });
    }

    private void DeleteSelected(object sender, EventArgs e)
    {
        var checkedItems = _libraryList.Items.Cast<ListViewItem>()
            .Where(item => item.Checked)
            .ToList();

        if (checkedItems.Count == 0)
        {
            MessageBox.Show("Please check at least one item to delete", "ScreenClipper", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var paths = checkedItems
            .Select(item => item.Tag?.ToString())
            .Where(path => !string.IsNullOrEmpty(path))
            .ToList();

        if (paths.Count == 0) return;

        var message = paths.Count == 1
            ? $"Delete {Path.GetFileName(paths[0])}?"
            : $"Delete {paths.Count} selected items?";

        if (MessageBox.Show(message, "Confirm", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
        {
            int deleted = 0;
            int failed = 0;
            foreach (var path in paths)
            {
                try
                {
                    File.Delete(path);
                    deleted++;
                }
                catch
                {
                    failed++;
                }
            }

            if (failed > 0)
            {
                MessageBox.Show($"Deleted {deleted} items, {failed} failed", "Result", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            LoadLibrary();
        }
    }

    private void PlaySelected(object sender, EventArgs e)
    {
        if (_libraryList.SelectedItems.Count == 0) return;

        var item = _libraryList.SelectedItems[0];
        var path = item.Tag?.ToString();

        if (string.IsNullOrEmpty(path)) return;

        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Failed to open: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void OpenClipFolder(object sender, EventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_settings.ClipFolder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_settings.ClipFolder}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Failed to open folder: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void AddLog(string msg)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action(() => AddLog(msg))); } catch { }
            return;
        }
        var line = $"[{DateTime.Now:HH:mm:ss}] {msg}\r\n";
        if (_logBox != null && !_logBox.IsDisposed)
        {
            _logBox.AppendText(line);
            _logBox.SelectionStart = _logBox.Text.Length;
            _logBox.ScrollToCaret();
        }
        Console.WriteLine(line.TrimEnd());
    }

    private static string Quote(string a) =>
        a.Contains(' ') || a.Contains('"') ? "\"" + a.Replace("\"", "\\\"") + "\"" : a;

    protected override void WndProc(ref Message m)
    {
        _hotkeys.HandleMessage(ref m);
        base.WndProc(ref m);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _settings.WindowX = Location.X;
        _settings.WindowY = Location.Y;
        _settings.WindowWidth = Width;
        _settings.WindowHeight = Height;
        _settings.Save();

        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            _tray.ShowBalloonTip(1000, "ScreenClipper", "App minimized to tray", ToolTipIcon.Info);
        }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _uiTimer.Dispose();
            _tray.Dispose();
            _recorder.Dispose();
        }
        base.Dispose(disposing);
    }
}

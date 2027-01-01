using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using SimpleRecorder.Engine;

namespace SimpleRecorder;

public partial class MainWindow : Window
{
    sealed record Source(string Text, SourceKind Kind, MonitorInfo? Monitor = null, string? Exe = null, string? Title = null)
    { public override string ToString() => Text; }
    sealed record Choice<T>(string Text, T Value) { public override string ToString() => Text; }

    const long MinimumFree = 2_000_000_000;
    readonly Settings _s = Settings.Load(Settings.DefaultPath);
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    List<GpuInfo> _gpus = [];
    List<MonitorInfo> _monitors = [];
    string? _ffmpeg;
    AudioSource? _desktop, _mic;
    RecordingSession? _recording;
    RecordingSign? _sign;
    bool _loading = true, _starting, _closeWhenDone;
    int _tick;
    HwndSource? _hwnd;

    public MainWindow()
    {
        InitializeComponent();
        ApplyColours();
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnPreferenceChanged;
        ShowQuickSetups();
        SizeBox.ItemsSource = new Choice<(int, int)>[]
        {
            new("Same as the source", (0, 0)), new("3840 × 2160 (4K)", (3840, 2160)), new("2560 × 1440 (1440p)", (2560, 1440)),
            new("1920 × 1080 (1080p)", (1920, 1080)), new("1280 × 720 (720p)", (1280, 720)), new("Custom…", (-1, -1)),
        };
        FpsBox.ItemsSource = new[] { "24", "30", "60", "120", "144" };
        RateBox.ItemsSource = new Choice<RateControl>[]
        {
            new("Constant quality", RateControl.Quality), new("Variable bitrate (VBR)", RateControl.Variable), new("Constant bitrate (CBR)", RateControl.Constant),
        };
        ContainerBox.ItemsSource = new Choice<string>[] { new("MKV", "mkv"), new("MP4 (converted when you stop)", "mp4") };
        SignBox.ItemsSource = new Choice<SignPlace>[]
        {
            new("Off", SignPlace.Off), new("Top left of the screen", SignPlace.TopLeft), new("Top right of the screen", SignPlace.TopRight),
            new("Bottom left of the screen", SignPlace.BottomLeft), new("Bottom right of the screen", SignPlace.BottomRight),
        };
        Loaded += async (_, _) => await LoadAsync();
        SourceInitialized += (_, _) =>
        {
            _hwnd = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            _hwnd.AddHook(Hook);
            SetHotkey(_s.Hotkey);
            ApplyColours();
        };
        _timer.Tick += (_, _) => Tick();
    }

    /// <summary>Follows Windows' light or dark mode, like the title bar and menus do by themselves.</summary>
    void ApplyColours()
    {
        bool light = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is not 0;
        Resources.MergedDictionaries[0] = new ResourceDictionary { Source = new Uri($"Look/{(light ? "Light" : "Dark")}.xaml", UriKind.Relative) };
        if (_hwnd == null) return;
        var c = ((System.Windows.Media.LinearGradientBrush)FindResource("WindowFace")).GradientStops[0].Color;
        int title = c.R | c.G << 8 | c.B << 16;
        DwmSetWindowAttribute(_hwnd.Handle, 35 /* caption colour */, ref title, 4);
    }

    void OnPreferenceChanged(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs e) => Dispatcher.BeginInvoke(ApplyColours);

    async Task LoadAsync()
    {
        _ffmpeg = Encoders.FindFfmpeg();
        if (_ffmpeg == null) { Status.Text = "FFmpeg wasn't found. Install it with: winget install Gyan.FFmpeg"; return; }
        List<EncoderInfo> encoders;
        try
        {
            ListSources();
            encoders = await Encoders.ProbeAsync(_ffmpeg);
            DesktopBox.ItemsSource = AudioSource.List(true);
            MicBox.ItemsSource = new[] { new AudioDevice(null, "None") }.Concat(AudioSource.List(false)).ToList();
        }
        catch (Exception e) { Status.Text = "Couldn't read this PC's devices: " + e.Message; return; }
        EncoderBox.ItemsSource = encoders;
        if (encoders.Count == 0 || _monitors.Count == 0) { Status.Text = "No working encoder or monitor was found."; return; }
        if (!encoders.Any(e => e.Id == _s.Encoder)) { _s.Encoder = encoders[0].Id; _s.Preset = encoders[0].DefaultPreset; _s.Quality = encoders[0].DefaultQuality; }
        Show(_s);
        RestartAudio();
        RecordButton.IsEnabled = true;
        Status.Text = "Ready";
        Detail.Text = ReadyHint;
        _timer.Start();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaysChanged;
    }

    void ListSources()
    {
        (_gpus, _monitors) = Displays.Enumerate();
        var windows = AppWindows.List();
        var list = _monitors.Select(m => new Source("Monitor: " + m, SourceKind.Monitor, m)).ToList();
        list.Add(new("Game in front (press start key)", SourceKind.Front));
        list.AddRange(windows.Where(w => w.Exe != "").DistinctBy(w => (w.Exe, w.Title)).Select(w => new Source("Window: " + w.Title, SourceKind.Window, null, w.Exe, w.Title)));
        // A game that isn't running right now stays chosen.
        if (_s.Source == SourceKind.Window && AppWindows.Find(_s, windows) == null)
            list.Add(new($"Window: {_s.WindowTitle} (not running)", SourceKind.Window, null, _s.WindowExe, _s.WindowTitle));
        SourceBox.ItemsSource = list;
        GpuBox.ItemsSource = new[] { new Choice<string?>("Automatic", null) }.Concat(_gpus.Select(g => new Choice<string?>(g.Name, g.Name))).ToList();
    }

    void OnDisplaysChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(() =>
    {
        _loading = true;
        ListSources();
        Show(_s);
    });

    // ---- settings <-> window ----

    void Show(Settings s)
    {
        _loading = true;
        SelectSource(s);
        var sizes = SizeBox.Items.Cast<Choice<(int, int)>>().ToList();
        SizeBox.SelectedItem = sizes.FirstOrDefault(c => c.Value == (s.Width, s.Height)) ?? sizes[^1];
        WidthBox.Text = s.Width.ToString(); HeightBox.Text = s.Height.ToString();
        FpsBox.Text = s.Fps.ToString();
        Select<string?>(GpuBox, s.CaptureGpu);
        CursorBox.IsChecked = s.ShowCursor;
        HdrBox.IsChecked = s.KeepHdrHighlights;
        ExtraQualityBox.IsChecked = s.ExtraQuality;
        EncoderBox.SelectedItem = EncoderBox.Items.Cast<EncoderInfo>().First(e => e.Id == s.Encoder);
        ShowEncoder();
        Select(RateBox, s.RateControl);
        BitrateBox.Text = s.BitrateMbps.ToString(); MaxBox.Text = s.MaxBitrateMbps.ToString();
        KeyframeBox.Text = s.KeyframeSeconds.ToString(CultureInfo.CurrentCulture);
        ExtraBox.Text = s.ExtraArgs;
        SelectDevice(DesktopBox, s.DesktopDevice);
        SelectDevice(MicBox, s.MicDevice);
        MicFirstBox.IsChecked = s.MicFirst;
        FolderBox.Text = s.Folder;
        Select(ContainerBox, s.Container);
        HotkeyBox.Text = s.Hotkey;
        Select(SignBox, s.Sign);
        _loading = false;
        UpdateRows();
    }

    void SelectSource(Settings s)
    {
        var list = SourceBox.Items.Cast<Source>().Where(x => x.Kind == s.Source).ToList();
        SourceBox.SelectedItem = s.Source switch
        {
            SourceKind.Monitor => list.FirstOrDefault(x => x.Monitor!.DeviceName == s.Monitor),
            SourceKind.Window => list.FirstOrDefault(x => x.Exe == s.WindowExe && x.Title == s.WindowTitle) ?? list.FirstOrDefault(x => x.Exe == s.WindowExe),
            _ => list.FirstOrDefault(),
        } ?? SourceBox.Items[0];
    }

    void OnSourcesOpened(object? sender, EventArgs e)
    {
        if (_loading) return;
        _loading = true;
        ListSources();
        SelectSource(_s);
        Select<string?>(GpuBox, _s.CaptureGpu);
        _loading = false;
    }

    /// <summary>The monitor that is recorded, or that the chosen window is on.</summary>
    MonitorInfo CurrentMonitor()
    {
        if (SourceBox.SelectedItem is Source { Monitor: { } m }) return m;
        var w = _s.Source == SourceKind.Window ? AppWindows.Find(_s, AppWindows.List()) : null;
        return w == null ? _monitors[0] : AppWindows.MonitorOf(w.Handle, _monitors);
    }

    static void Select<T>(ComboBox box, T value) =>
        box.SelectedItem = box.Items.Cast<Choice<T>>().FirstOrDefault(c => Equals(c.Value, value)) ?? box.Items[0];

    /// <summary>A device that is unplugged right now stays chosen (and is picked up when it returns) instead of silently becoming another.</summary>
    static void SelectDevice(ComboBox box, string? id)
    {
        var list = box.Items.Cast<AudioDevice>().ToList();
        var found = list.FirstOrDefault(d => d.Id == id);
        if (found == null) { list.Add(found = new AudioDevice(id, "Not connected")); box.ItemsSource = list; }
        box.SelectedItem = found;
    }

    void ShowEncoder()
    {
        var e = (EncoderInfo)EncoderBox.SelectedItem;
        PresetBox.ItemsSource = e.Presets;
        PresetBox.SelectedItem = e.Presets.Contains(_s.Preset) ? _s.Preset : e.DefaultPreset;
        QualitySlider.Maximum = e.MaxQuality;
        QualitySlider.Value = _s.Quality;
        QualityText.Text = _s.Quality.ToString();
    }

    void OnEncoder(object sender, SelectionChangedEventArgs args)
    {
        if (_loading || EncoderBox.SelectedItem is not EncoderInfo e) return;
        _loading = true;
        (_s.Encoder, _s.Preset, _s.Quality) = (e.Id, e.DefaultPreset, e.DefaultQuality);
        ShowEncoder();
        _loading = false;
        ReadWindow();
    }

    void OnExtraQuality(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        // Presets run from p1 to p7; ticking the box takes at least p5, unticking goes back to the normal one.
        int i = PresetBox.SelectedIndex;
        PresetBox.SelectedIndex = ExtraQualityBox.IsChecked == true ? Math.Max(i, 4) : i == 4 ? 3 : i;
        ReadWindow();
    }

    void OnQuality(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        QualityText.Text = ((int)e.NewValue).ToString();
        ReadWindow();
    }

    // An editable ComboBox reports the selection before its text changes, so read the window just after.
    void OnChanged(object sender, RoutedEventArgs e) { if (!_loading) Dispatcher.BeginInvoke(ReadWindow, DispatcherPriority.Input); }

    void ReadWindow()
    {
        if (_loading) return;
        if (SourceBox.SelectedItem is Source source)
        {
            _s.Source = source.Kind;
            if (source.Monitor != null) _s.Monitor = source.Monitor.DeviceName;
            if (source.Kind == SourceKind.Window) (_s.WindowExe, _s.WindowTitle) = (source.Exe, source.Title);
        }
        var size = ((Choice<(int, int)>)SizeBox.SelectedItem).Value;
        if (size.Item1 >= 0) (_s.Width, _s.Height) = size;
        else
        {
            var native = CurrentMonitor();
            (_s.Width, _s.Height) = (Number(WidthBox, 128, 7680, _s.Width > 0 ? _s.Width : native.Width) & ~1, Number(HeightBox, 128, 4320, _s.Height > 0 ? _s.Height : native.Height) & ~1);
            WidthBox.Text = _s.Width.ToString(); HeightBox.Text = _s.Height.ToString();
        }
        if (int.TryParse(FpsBox.Text, out int fps) && fps is >= 1 and <= 240) _s.Fps = fps; else FpsBox.Text = _s.Fps.ToString();
        _s.CaptureGpu = ((Choice<string?>)GpuBox.SelectedItem).Value;
        _s.ShowCursor = CursorBox.IsChecked == true;
        _s.KeepHdrHighlights = HdrBox.IsChecked == true;
        _s.ExtraQuality = ExtraQualityBox.IsChecked == true;
        _s.Preset = (string)PresetBox.SelectedItem;
        _s.RateControl = ((Choice<RateControl>)RateBox.SelectedItem).Value;
        _s.Quality = (int)QualitySlider.Value;
        _s.BitrateMbps = Number(BitrateBox, 1, 800, _s.BitrateMbps);
        _s.MaxBitrateMbps = Math.Max(_s.BitrateMbps, Number(MaxBox, 1, 800, _s.MaxBitrateMbps));
        MaxBox.Text = _s.MaxBitrateMbps.ToString();
        if (double.TryParse(KeyframeBox.Text, out double k) && k is > 0 and <= 20) _s.KeyframeSeconds = k; else KeyframeBox.Text = _s.KeyframeSeconds.ToString(CultureInfo.CurrentCulture);
        _s.ExtraArgs = ExtraBox.Text;
        _s.Container = ((Choice<string>)ContainerBox.SelectedItem).Value;
        _s.Sign = ((Choice<SignPlace>)SignBox.SelectedItem).Value;
        _s.MicFirst = MicFirstBox.IsChecked == true;
        UpdateRows();
        Save();

        static int Number(TextBox box, int min, int max, int fallback)
        {
            int v = int.TryParse(box.Text, out int n) ? Math.Clamp(n, min, max) : fallback;
            box.Text = v.ToString();
            return v;
        }
    }

    void Save()
    {
        try { _s.Save(Settings.DefaultPath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Detail.Text = "Couldn't save your settings: " + e.Message; }
    }

    void UpdateRows()
    {
        static Visibility If(bool b) => b ? Visibility.Visible : Visibility.Collapsed;
        CustomSize.Visibility = If(((Choice<(int, int)>)SizeBox.SelectedItem).Value.Item1 < 0);
        QualityRow.Visibility = QualityHint.Visibility = If(_s.RateControl == RateControl.Quality);
        BitrateRow.Visibility = If(_s.RateControl != RateControl.Quality);
        MaxPanel.Visibility = If(_s.RateControl == RateControl.Variable);
        bool mic = _s.MicDevice != null, micFirst = mic && _s.MicFirst;
        MicFirstBox.IsEnabled = mic;
        DesktopLabel.Text = micFirst ? "2 · Desktop" : "1 · Desktop";
        MicLabel.Text = micFirst ? "1 · Microphone" : mic ? "2 · Microphone" : "Microphone";
        if (_monitors.Count == 0 || EncoderBox.SelectedItem is not EncoderInfo e) return;
        var m = CurrentMonitor();
        ExtraQualityBox.Visibility = If(e.Family == EncoderFamily.Nvenc);
        HdrBox.Visibility = If(_s.Source == SourceKind.Front ? _monitors.Any(x => x.Hdr) : m.Hdr);
        var gpu = RecordingSession.PickCaptureGpu(_s, m, _gpus);
        double pixels = (double)(_s.Width > 0 ? _s.Width : m.Width) * (_s.Height > 0 ? _s.Height : m.Height) * _s.Fps;
        GpuHint.Text = (_s.Source == SourceKind.Monitor ? $"This monitor is plugged into the {m.Gpu.Name}. " : "Records only that window, even when something covers it. Works the AMD chip harder than recording the whole monitor. ")
            + (e.Family == EncoderFamily.Amf && pixels > 3840.0 * 2160 * 75 ? "This is more than the AMD encoder can keep up with: use NVIDIA, or a lower resolution or frame rate."
            : m.Hdr && !gpu.IsNvidia && _gpus.Any(g => g.IsNvidia) ? "Uses none of the RTX's memory, but HDR is too much for this chip at 4K60: Automatic is much smoother."
            : e.Family == EncoderFamily.Nvenc ? "NVENC takes roughly 0.6–0.8 GB of the RTX's memory at 4K. An AMD encoder takes much less."
            : gpu.IsNvidia ? "Captured on the RTX, using roughly 0.2 GB of its memory at 4K. Capture on the AMD chip to use none, with less smooth 4K60."
            : "Uses none of the RTX's memory, but 4K60 can repeat frames when this chip is busy.");
    }

    // ---- quick setup buttons ----

    static readonly Dictionary<string, Settings> BuiltIn = new()
    {
        ["Desktop explainer"] = new() { Encoder = "hevc_nvenc", Preset = "p5", Quality = 16, Container = "mp4", BitrateMbps = 50, MaxBitrateMbps = 80 },
        ["Gameplay"] = new() { Encoder = "hevc_amf", Preset = "speed", RateControl = RateControl.Variable, BitrateMbps = 50, MaxBitrateMbps = 80, KeepHdrHighlights = true },
    };

    Settings QuickSetup(string name) => _s.QuickSetups?.GetValueOrDefault(name) ?? BuiltIn[name];

    void OnQuickSetup(object sender, RoutedEventArgs e)
    {
        if (EncoderBox.Items.Count == 0) return;
        _s.TakeRecordingOptions(QuickSetup((string)((Button)sender).Content));
        if (!EncoderBox.Items.Cast<EncoderInfo>().Any(x => x.Id == _s.Encoder))
        {
            var other = (EncoderInfo)EncoderBox.Items[0];
            (_s.Encoder, _s.Preset, _s.Quality) = (other.Id, other.DefaultPreset, other.DefaultQuality);
        }
        Show(_s);
        Save();
    }

    void OnChangeButtons(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        button.ContextMenu.PlacementTarget = button;
        button.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        button.ContextMenu.IsOpen = true;
    }

    void OnSaveToButton(object sender, RoutedEventArgs e)
    {
        if (EncoderBox.Items.Count == 0) return;
        ReadWindow();
        string name = (string)((MenuItem)sender).Tag;
        var setup = new Settings();
        setup.TakeRecordingOptions(_s);
        (_s.QuickSetups ??= [])[name] = setup;
        Save();
        ShowQuickSetups();
        Status.Text = $"“{name}” now uses these settings";
        Detail.Text = Describe(setup);
    }

    void OnResetButtons(object sender, RoutedEventArgs e)
    {
        _s.QuickSetups = null;
        Save();
        ShowQuickSetups();
        Status.Text = "Both quick setups are back to the original settings";
        Detail.Text = "";
    }

    void ShowQuickSetups()
    {
        foreach (var b in new[] { ExplainerButton, GameplayButton }) b.ToolTip = Describe(QuickSetup((string)b.Content));
    }

    static string Describe(Settings s) => string.Join("  ·  ",
        Encoders.All.FirstOrDefault(e => e.Id == s.Encoder)?.Name ?? s.Encoder,
        s.Width > 0 ? $"{s.Width}×{s.Height}" : "source's resolution",
        $"{s.Fps} fps",
        s.RateControl switch
        {
            RateControl.Quality => $"quality level {s.Quality}",
            RateControl.Variable => $"{s.BitrateMbps}–{s.MaxBitrateMbps} Mbps",
            _ => $"{s.BitrateMbps} Mbps",
        },
        s.ExtraQuality ? "higher quality" : "normal quality",
        s.CaptureGpu == null ? "automatic capture" : "captured on " + s.CaptureGpu,
        s.Container.ToUpperInvariant());

    void OnAudio(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        _s.DesktopDevice = ((AudioDevice)DesktopBox.SelectedItem).Id;
        _s.MicDevice = ((AudioDevice)MicBox.SelectedItem).Id;
        RestartAudio();
        UpdateRows();
        Save();
    }

    void RestartAudio()
    {
        _desktop?.Dispose();
        _mic?.Dispose();
        _desktop = new AudioSource(true, _s.DesktopDevice);
        _mic = _s.MicDevice == null ? null : new AudioSource(false, _s.MicDevice);
    }

    void OnChooseFolder(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Where should recordings go?" };
        if (Directory.Exists(_s.Folder)) dialog.InitialDirectory = _s.Folder;
        if (dialog.ShowDialog(this) != true) return;
        FolderBox.Text = _s.Folder = dialog.FolderName;
        Save();
    }

    void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_s.Folder);
            Process.Start(new ProcessStartInfo(_s.Folder) { UseShellExecute = true });
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException or Win32Exception) { Detail.Text = x.Message; }
    }

    // ---- recording ----

    async void OnRecord(object? sender, RoutedEventArgs? e)
    {
        if (_recording != null) { Stop(); return; }
        if (_starting || !RecordButton.IsEnabled || _ffmpeg == null || _monitors.Count == 0) return;
        ReadWindow();
        _starting = true;
        Options.IsEnabled = false;
        RecordButton.IsEnabled = false;
        Status.Text = "Starting…";
        Detail.Text = "";
        try
        {
            if (FreeSpace() is < MinimumFree) throw new InvalidOperationException("There is less than 2 GB free on that drive.");
            _recording = RecordingSession.Start(_s, (EncoderInfo)EncoderBox.SelectedItem, _gpus, _ffmpeg, _desktop!, _mic);
            await _recording.Started;
            // Keep the PC and its screen awake during long recordings.
            SetThreadExecutionState(0x80000003);
            ShowRecording("Stop recording", true);
            _sign = RecordingSign.Open(_recording.Monitor, _s.Sign);
            RecordButton.IsEnabled = true;
            string file = await _recording.Completion;
            _stopReason ??= _recording.StopReason;
            Status.Text = "Saved " + Path.GetFileName(file);
            Detail.Text = $"{file}  ·  {new FileInfo(file).Length / 1e6:N0} MB" + (_stopReason is { } why ? "  ·  " + why : "");
        }
        catch (Exception x)
        {
            Status.Text = "Recording failed";
            Detail.Text = x.Message;
        }
        SetThreadExecutionState(0x80000000);
        _stopReason = null;
        _recording = null;
        // The last captured pictures belong to Windows Runtime objects that hold video memory until they are collected.
        await Task.Run(() => { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); });
        _starting = false;
        Options.IsEnabled = true;
        ShowRecording("Start recording", false);
        RecordButton.IsEnabled = true;
        if (_closeWhenDone) Close();
    }

    string? _stopReason;

    void Stop()
    {
        _recording?.Stop();
        RecordButton.IsEnabled = false;
        ShowRecording("Finishing…", false);
        Status.Text = "Finishing the file…";
        Detail.Text = "";
    }

    static readonly ImageSource RedDot = new DrawingImage(new GeometryDrawing(new SolidColorBrush(Color.FromRgb(0xF0, 0x20, 0x20)), new Pen(Brushes.White, 1.5), new EllipseGeometry(new Point(8, 8), 7, 7)));

    void ShowRecording(string button, bool recording)
    {
        RecordText.Text = button;
        TaskbarItemInfo.Overlay = recording ? RedDot : null;
        if (!recording) { _sign?.Close(); _sign = null; }
        StartShape.Visibility = button == "Start recording" ? Visibility.Visible : Visibility.Collapsed;
        StopShape.Visibility = recording ? Visibility.Visible : Visibility.Collapsed;
        if (recording)
        {
            RecordButton.ClearValue(StyleProperty); // an ordinary button
            Bar.SetResourceReference(Border.BackgroundProperty, "RecordingFace");
            Bar.SetResourceReference(Border.BorderBrushProperty, "RecordingEdge");
        }
        else
        {
            RecordButton.Style = (Style)FindResource("RecordStyle");
            Bar.ClearValue(Border.BackgroundProperty);
            Bar.ClearValue(Border.BorderBrushProperty);
        }
    }

    string ReadyHint => _hotkeyWorks ? $"{_s.Hotkey} also starts and stops" : "";

    // The end of the path says more than its beginning.
    void OnFolderShown(object sender, RoutedEventArgs e) =>
        Dispatcher.BeginInvoke(() => FolderBox.ScrollToHorizontalOffset(double.MaxValue), DispatcherPriority.Loaded);

    long? FreeSpace()
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(_s.Folder))!).AvailableFreeSpace; }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return null; } // network folder
    }

    void Tick()
    {
        DesktopMeter.Update(_desktop?.TakePeak() ?? 0);
        MicMeter.Update(_mic?.TakePeak() ?? 0);
        if (++_tick % 10 != 0 || _recording == null || !RecordButton.IsEnabled) return;
        var st = _recording.Stats;
        long? free = FreeSpace();
        _sign?.Update(st.Elapsed);
        Status.Text = $"Recording  {st.Elapsed:hh\\:mm\\:ss}";
        double perSecond = st.Bytes / Math.Max(1, st.Elapsed.TotalSeconds);
        var parts = new List<string> { $"{st.Bytes / 1e6:N0} MB" };
        if (free is { } f && st.Elapsed.TotalSeconds > 5 && perSecond > 0) parts.Add($"room for about {TimeSpan.FromSeconds(Math.Min(f / perSecond, 3_000_000)).TotalHours:0.#} more hours");
        if (st.Dropped > 0) parts.Add($"{st.Dropped} frames skipped");
        if (st.SecondsBehind > 1) parts.Add("the encoder can't keep up: try a faster preset, or a lower resolution or frame rate");
        if (_desktop?.Error != null) parts.Add("desktop audio device is missing");
        if (_mic?.Error != null) parts.Add("microphone is missing");
        Detail.Text = string.Join("  ·  ", parts);
        if (free < MinimumFree) { _stopReason = "stopped because the drive was nearly full"; Stop(); }
    }

    void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_recording != null || _starting)
        {
            // Finish the file first, then close.
            e.Cancel = true;
            _closeWhenDone = true;
            Stop();
            return;
        }
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaysChanged;
        Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnPreferenceChanged;
        if (_hwnd != null) UnregisterHotKey(_hwnd.Handle, 1);
        _timer.Stop();
        _desktop?.Dispose();
        _mic?.Dispose();
    }

    // ---- start/stop key ----

    void OnHotkeyKey(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Tab) return;
        e.Handled = true;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin) return;
        var mods = Keyboard.Modifiers;
        if (mods is ModifierKeys.None or ModifierKeys.Shift && key is < Key.F1 or > Key.F24) { Detail.Text = "Use an F key, or add Ctrl or Alt."; return; }
        string text = (mods.HasFlag(ModifierKeys.Control) ? "Ctrl+" : "") + (mods.HasFlag(ModifierKeys.Shift) ? "Shift+" : "") + (mods.HasFlag(ModifierKeys.Alt) ? "Alt+" : "") + key;
        if (!SetHotkey(text)) { SetHotkey(_s.Hotkey); Detail.Text = $"{text} is already used by another program."; return; }
        _s.Hotkey = HotkeyBox.Text = text;
        Detail.Text = Status.Text == "Ready" ? ReadyHint : "";
        Save();
    }

    bool _hotkeyWorks;

    bool SetHotkey(string text)
    {
        if (_hwnd == null) return false;
        UnregisterHotKey(_hwnd.Handle, 1);
        uint mods = 0x4000; // no auto-repeat
        var parts = text.Split('+');
        foreach (var p in parts[..^1]) mods |= p switch { "Alt" => 1u, "Ctrl" => 2u, "Shift" => 4u, _ => 0u };
        return _hotkeyWorks = Enum.TryParse(parts[^1], out Key key) && RegisterHotKey(_hwnd.Handle, 1, mods, (uint)KeyInterop.VirtualKeyFromKey(key));
    }

    nint Hook(nint hwnd, int msg, nint w, nint l, ref bool handled)
    {
        if (msg == 0x0312 && !HotkeyBox.IsKeyboardFocused) { handled = true; if (RecordButton.IsEnabled) OnRecord(null, null); }
        return 0;
    }

    [DllImport("dwmapi")] static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
    [DllImport("user32")] static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint key);
    [DllImport("user32")] static extern bool UnregisterHotKey(nint hwnd, int id);
    [DllImport("kernel32")] static extern uint SetThreadExecutionState(uint flags);
}

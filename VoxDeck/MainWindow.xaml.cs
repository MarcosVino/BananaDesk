using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace VoxDeck;

public partial class MainWindow : Window
{
    private readonly SoundboardStore _store = new();
    private readonly AudioEngine _audio = new();
    private readonly AiVoiceStage _aiVoice = new();
    private readonly GlobalHotkeyHook _hotkeys = new();
    private readonly DispatcherTimer _uiTimer;
    private readonly Dictionary<string, Border> _padCardBorders = [];
    private readonly Dictionary<string, (Slider Slider, TextBlock ValueLabel)> _labSliders = [];

    private AppConfig _config = new();
    private HardwareProfile? _hwProfile;
    private SupportConfig _supportConfig = new();
    private UpdateCheckResult? _pendingUpdate;
    private WinForms.NotifyIcon? _trayIcon;
    private bool _isInitializing = true;
    private bool _reallyClosing;
    private bool _shownTrayTip;
    private bool _aiBusy;
    private bool _aiWarningAcceptedThisSession;
    private string _recTargetMode = ""; // "ref" | "phrase"
    private string? _offlineSourceWavPath;
    private int _memTickCounter;
    private Action<string>? _pendingHotkeyTarget;

    private static readonly HashSet<string> SupportedExts =
        new(StringComparer.OrdinalIgnoreCase) { ".mp3", ".wav", ".ogg", ".m4a", ".aac", ".wma", ".aiff", ".flac" };

    private static readonly HashSet<string> SupportedCloneExts =
        new(StringComparer.OrdinalIgnoreCase) { ".mp3", ".wav", ".ogg", ".m4a", ".aac", ".wma", ".aiff", ".flac", ".mp4", ".mov", ".mkv", ".avi", ".webm" };

    public MainWindow()
    {
        InitializeComponent();

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _uiTimer.Tick += UiTimer_Tick;

        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        ApplyBananaLabWindowChrome();
        _config = _store.LoadOrCreateConfig();
        SetupTrayIcon();
        BuildVoiceLabSliders();
        PopulateDevicesAndApplyConfig();
        RenderSoundPads();
        RenderVoicePresets();
        RenderAiVoices();
        SyncAiSlidersFromConfig();
        RefreshGlobalHotkeyButtons();

        _audio.Dsp.ExternalAiStage = _aiVoice;
        _aiVoice.StatusChanged += msg => Dispatcher.BeginInvoke(() => UpdateAiStatusUi(msg));
        _audio.StatusChanged += status => Dispatcher.BeginInvoke(() => UpdateEngineStatusUi(status));
        _hotkeys.HotkeyPressed += combo => Dispatcher.BeginInvoke(() => OnGlobalHotkey(combo));
        _hotkeys.HotkeyCaptured += combo => Dispatcher.BeginInvoke(() => OnHotkeyCaptured(combo));
        _hotkeys.Install();

        // Pre-decode all soundboard files in background so first trigger is <5ms
        Task.Run(() => _store.PreloadAll(_config.SoundPads));

        _isInitializing = false;
        _config.LaunchCount++;
        SaveConfigSafe();
        UpdateSupporterBadgeUi();

        SidebarVersionText.Text = $" • v{AppUpdater.CurrentVersion}";
        SettingsVersionTitle.Text = $"🍌 BananaDesk v{AppUpdater.CurrentVersion} — Família BananaLab";
        RestartAudioEngine();
        _uiTimer.Start();

        if (App.StartMinimizedToTray)
            Hide();

        // Detect GPU/VRAM, check GitHub Releases & fetch remote support config silently
        _ = InitializeHardwareAndUpdatesAsync();
    }

    private async Task InitializeHardwareAndUpdatesAsync()
    {
        try
        {
            _hwProfile = await HardwareAdvisor.DetectAsync();
            Dispatcher.Invoke(() =>
            {
                AiHardwareBadgeText.Text = _hwProfile.SummaryBadge;
                if (!_hwProfile.HasNvidiaCuda)
                {
                    AiHardwareBadge.Background = BrushFromHex("#22E7654F");
                    AiHardwareBadge.BorderBrush = BrushFromHex("#5CE7654F");
                    AiHardwareBadgeText.Foreground = BrushFromHex("#F3A395");
                }
                UpdateAiPerfWarningUi();
            });
        }
        catch { }

        try { _supportConfig = await SupportManager.FetchConfigAsync(); } catch { }

        await Task.Delay(2500);
        await CheckUpdatesInternalAsync(silent: true);

        // Polite periodic voluntary support reminder (never interrupts --tray startup or 1st/2nd open)
        if (!App.StartMinimizedToTray && SupportManager.ShouldShowPeriodicReminder(_config, _supportConfig, DateTime.UtcNow))
        {
            await Task.Delay(2000);
            Dispatcher.Invoke(() =>
            {
                if (IsVisible && WindowState != WindowState.Minimized)
                {
                    _config.LastSupportPromptUtc = DateTime.UtcNow.ToString("O");
                    SaveConfigSafe();
                    ShowSupportDialog();
                }
            });
        }
    }

    private void UpdateSupporterBadgeUi()
    {
        if (BtnSidebarSupport == null) return;
        BtnSidebarSupport.Content = _config.IsSupporter
            ? "💛 Apoiador BananaLab"
            : "💛 Apoiar o BananaDesk";
    }

    private async void OpenSupportDialog_Click(object sender, RoutedEventArgs e)
    {
        try { _supportConfig = await SupportManager.FetchConfigAsync(); } catch { }
        ShowSupportDialog();
    }

    private void ShowSupportDialog()
    {
        var sup = _supportConfig;
        var dlg = CreateThemedDialog("Apoie o BananaDesk — BananaLab", 530);

        var root = new StackPanel { Margin = new Thickness(22) };

        // Free-forever project badge
        var pill = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = BrushFromHex("#24F5C842"),
            BorderBrush = BrushFromHex("#66F5C842"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(9, 3, 9, 3),
            Margin = new Thickness(0, 0, 0, 10),
            Child = new TextBlock
            {
                Text = "🍌 100% GRATUITO PARA SEMPRE • PROJETO INDEPENDENTE",
                FontSize = 10, FontWeight = FontWeights.Bold, Foreground = BrushFromHex("#F5C842")
            }
        };
        root.Children.Add(pill);

        root.Children.Add(new TextBlock
        {
            Text = sup.Title,
            FontSize = 18, FontWeight = FontWeights.Bold, Foreground = BrushFromHex("#F4EDE1"),
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8)
        });

        root.Children.Add(new TextBlock
        {
            Text = sup.Subtitle,
            FontSize = 12.5, Foreground = BrushFromHex("#B5A893"),
            TextWrapping = TextWrapping.Wrap, LineHeight = 19, Margin = new Thickness(0, 0, 0, 14)
        });

        // Pix Copy Box (shown automatically whenever pixKey is filled in site/support.json!)
        if (!string.IsNullOrWhiteSpace(sup.PixKey))
        {
            var pixCard = new Border
            {
                Background = BrushFromHex("#241F18"),
                BorderBrush = BrushFromHex("#4DF5C842"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 0, 0, 14)
            };
            var pixDock = new DockPanel();
            var copyBtn = new Button
            {
                Content = "📋 Copiar Pix",
                Style = (Style)FindResource("BananaButton"),
                Padding = new Thickness(12, 5, 12, 5),
                MinHeight = 30, FontSize = 12
            };
            copyBtn.Click += (_, _) =>
            {
                try { Clipboard.SetText(sup.PixKey); copyBtn.Content = "✅ Pix Copiado!"; } catch { }
            };
            DockPanel.SetDock(copyBtn, Dock.Right);

            var pixInfo = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
            pixInfo.Children.Add(new TextBlock { Text = sup.PixLabel, FontSize = 10.5, FontWeight = FontWeights.Bold, Foreground = BrushFromHex("#F5C842") });
            pixInfo.Children.Add(new TextBlock { Text = sup.PixKey, FontSize = 12.5, Foreground = BrushFromHex("#F4EDE1"), TextTrimming = TextTrimming.CharacterEllipsis });

            pixDock.Children.Add(copyBtn);
            pixDock.Children.Add(pixInfo);
            pixCard.Child = pixDock;
            root.Children.Add(pixCard);
        }

        var btnRow = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };

        var btnThanks = new Button
        {
            Content = _config.IsSupporter ? "💛 Obrigado pelo apoio!" : "✨ Já apoiei!",
            Style = (Style)FindResource("PillButton"),
            Padding = new Thickness(11, 7, 11, 7), FontSize = 12,
            ToolTip = "Desbloqueia o selo de Apoiador e silencia lembretes por 90 dias"
        };
        btnThanks.Click += (_, _) =>
        {
            _config.IsSupporter = true;
            _config.LastSupportPromptUtc = DateTime.UtcNow.ToString("O");
            SaveConfigSafe();
            UpdateSupporterBadgeUi();
            dlg.Close();
        };
        DockPanel.SetDock(btnThanks, Dock.Left);

        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var btnFree = new Button
        {
            Content = "Continuar Grátis",
            Style = (Style)FindResource("PillButton"),
            Margin = new Thickness(0, 0, 8, 0)
        };
        btnFree.Click += (_, _) => dlg.Close();

        var btnDonate = new Button
        {
            Content = sup.DonateButtonLabel,
            Style = (Style)FindResource("BananaButton")
        };
        btnDonate.Click += (_, _) =>
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(sup.DonateUrl))
                    Process.Start(new ProcessStartInfo(sup.DonateUrl) { UseShellExecute = true });
            }
            catch { }
            dlg.Close();
        };

        rightBtns.Children.Add(btnFree);
        rightBtns.Children.Add(btnDonate);

        btnRow.Children.Add(btnThanks);
        btnRow.Children.Add(rightBtns);
        root.Children.Add(btnRow);

        dlg.Content = root;
        dlg.ShowDialog();
    }

    // --- Audio Routing & Persistence ---

    private void PopulateDevicesAndApplyConfig()
    {
        var inputs = AudioEngine.ListInputDevices();
        var outputs = AudioEngine.ListOutputDevices();

        InputDeviceCombo.ItemsSource = inputs;
        VirtualOutputCombo.ItemsSource = outputs;
        MonitorOutputCombo.ItemsSource = outputs;

        var selectedMic = inputs.FirstOrDefault(d => d.Id == _config.InputDeviceId)
                          ?? AudioEngine.PickDefaultMic(inputs);
        var selectedCable = outputs.FirstOrDefault(d => d.Id == _config.VirtualOutputDeviceId)
                            ?? AudioEngine.PickDefaultVirtualCable(outputs);
        var selectedMonitor = outputs.FirstOrDefault(d => d.Id == _config.MonitorOutputDeviceId)
                              ?? AudioEngine.PickDefaultMonitor(outputs);

        InputDeviceCombo.SelectedItem = selectedMic;
        VirtualOutputCombo.SelectedItem = selectedCable;
        MonitorOutputCombo.SelectedItem = selectedMonitor;

        _config.InputDeviceId = selectedMic?.Id;
        _config.VirtualOutputDeviceId = selectedCable?.Id;
        _config.MonitorOutputDeviceId = selectedMonitor?.Id;

        bool hasVb = outputs.Any(d => d.IsVirtualCable);
        VbCableBanner.Background = BrushFromHex(hasVb ? "#1D2618" : "#2A2213");
        VbCableBanner.BorderBrush = BrushFromHex(hasVb ? "#6B8DBF6A" : "#4DF5C842");
        VbCableBannerText.Foreground = BrushFromHex(hasVb ? "#8DBF6A" : "#F5C842");
        BtnDownloadVbCable.Visibility = hasVb ? Visibility.Collapsed : Visibility.Visible;
        VbCableBannerText.Text = hasVb
            ? "✅ VB-Audio Virtual Cable detectado! Selecione \"CABLE Output (VB-Audio Virtual Cable)\" como microfone no Discord."
            : "⚠️ VB-Cable não detectado. Clique ao lado para baixar o cabo virtual gratuito e conectar o BananaDesk ao Discord.";

        // Apply saved sliders & toggles
        MicVolSlider.Value = _config.MicVolume;
        SbCableVolSlider.Value = _config.SoundboardCableVolume;
        SbMonVolSlider.Value = _config.SoundboardMonitorVolume;
        NoiseGateCheck.IsChecked = _config.NoiseGateEnabled;
        NoiseGateSlider.Value = _config.NoiseGateThresholdDb;
        NoiseGateDbLabel.Text = $"{_config.NoiseGateThresholdDb:0} dB";
        OverlapCheck.IsChecked = _config.OverlapSounds;
        MinimizeToTrayCheck.IsChecked = _config.MinimizeToTray;
        ToggleFxBtn.IsChecked = _config.VoiceChangerEnabled;
        ToggleHearBtn.IsChecked = _config.HearMyself;
        ToggleMuteBtn.IsChecked = _config.MicMuted;
        UpdateMuteToggleStyle();

        SyncAudioFlags();
        SyncVoiceLabFromParams(_config.ActiveParams);
        UpdateActivePresetBadge();
    }

    private void SyncAudioFlags()
    {
        _audio.MicVolume = _config.MicVolume;
        _audio.SoundboardCableVolume = _config.SoundboardCableVolume;
        _audio.SoundboardMonitorVolume = _config.SoundboardMonitorVolume;
        _audio.MonitorMicVolume = _config.MonitorMicVolume;
        _audio.HearMyself = _config.HearMyself;
        _audio.MicMuted = _config.MicMuted;
        _audio.OverlapSounds = _config.OverlapSounds;
        _audio.Dsp.VoiceChangerEnabled = _config.VoiceChangerEnabled;
        _audio.Dsp.NoiseGateEnabled = _config.NoiseGateEnabled;
        _audio.Dsp.NoiseGateThresholdDb = _config.NoiseGateThresholdDb;
        _audio.Dsp.UpdateParams(_config.ActiveParams);

        MicVolLabel.Text = $"{(int)Math.Round(_config.MicVolume * 100)}%";
        SbCableVolLabel.Text = $"{(int)Math.Round(_config.SoundboardCableVolume * 100)}%";
        SbMonVolLabel.Text = $"{(int)Math.Round(_config.SoundboardMonitorVolume * 100)}%";
    }

    private void RestartAudioEngine()
    {
        _audio.Start(_config.InputDeviceId, _config.VirtualOutputDeviceId, _config.MonitorOutputDeviceId);
        UpdateEngineStatusUi(_audio.StatusText);
        SaveConfigSafe();
    }

    private void UpdateEngineStatusUi(string status)
    {
        EngineStatusText.Text = status;
        bool on = _audio.IsRunning;
        EngineStatusDot.Fill = BrushFromHex(on ? "#8DBF6A" : "#E7654F");
        EnginePill.Background = BrushFromHex(on ? "#248DBF6A" : "#22E7654F");
        EnginePill.BorderBrush = BrushFromHex(on ? "#6B8DBF6A" : "#5CE7654F");
        EnginePillText.Foreground = BrushFromHex(on ? "#8DBF6A" : "#F3A395");
        EnginePillText.Text = on ? "LIVE" : "OFF";
    }

    private void SaveConfigSafe()
    {
        try { _store.SaveConfig(_config); } catch { }
    }

    // --- Soundboard Rendering & Actions ---

    private void RenderSoundPads()
    {
        SoundPadsPanel.Children.Clear();
        _padCardBorders.Clear();

        string filter = (SearchSoundBox.Text ?? "").Trim();
        foreach (var pad in _config.SoundPads)
        {
            if (!string.IsNullOrEmpty(filter) &&
                !pad.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                !pad.Hotkey.Contains(filter, StringComparison.OrdinalIgnoreCase))
                continue;

            SoundPadsPanel.Children.Add(CreateSoundPadCard(pad));
        }

        // "+ Add Sound" warm bark dashed-feel card at the end
        var addCard = new Border
        {
            Width = 180, Height = 148, Margin = new Thickness(0, 0, 12, 12),
            CornerRadius = new CornerRadius(12),
            Background = BrushFromHex("#1B1712"),
            BorderBrush = BrushFromHex("#4A4033"),
            BorderThickness = new Thickness(1.2),
            Cursor = Cursors.Hand
        };
        var addStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        addStack.Children.Add(new TextBlock { Text = "➕", FontSize = 26, HorizontalAlignment = HorizontalAlignment.Center, Foreground = BrushFromHex("#F5C842") });
        addStack.Children.Add(new TextBlock { Text = "Adicionar Som", FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = BrushFromHex("#B5A893"), Margin = new Thickness(0, 6, 0, 0) });
        addCard.Child = addStack;
        addCard.MouseEnter += (_, _) => { addCard.Background = BrushFromHex("#241F18"); addCard.BorderBrush = BrushFromHex("#F5C842"); };
        addCard.MouseLeave += (_, _) => { addCard.Background = BrushFromHex("#1B1712"); addCard.BorderBrush = BrushFromHex("#4A4033"); };
        addCard.MouseLeftButtonUp += (_, _) => AddSound_Click(this, new RoutedEventArgs());
        SoundPadsPanel.Children.Add(addCard);
    }

    private Border CreateSoundPadCard(SoundPad pad)
    {
        var card = new Border
        {
            Width = 180, Height = 148, Margin = new Thickness(0, 0, 12, 12),
            CornerRadius = new CornerRadius(12),
            Background = BrushFromHex("#241F18"),
            BorderBrush = BrushFromHex("#332C23"),
            BorderThickness = new Thickness(1.2),
            Padding = new Thickness(12, 10, 12, 10),
            Cursor = Cursors.Hand,
            Tag = "#F5C842"
        };

        var root = new DockPanel();

        // Top row: Emoji in warm banana-tinted badge + quick edit/delete buttons
        var topRow = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        DockPanel.SetDock(topRow, Dock.Top);

        var delBtn = MakeTinyIconBtn("✕", "Remover som", () =>
        {
            _config.SoundPads.Remove(pad);
            _store.Invalidate(pad.FilePath);
            SaveConfigSafe();
            RenderSoundPads();
        });
        DockPanel.SetDock(delBtn, Dock.Right);

        var editBtn = MakeTinyIconBtn("✎", "Renomear som", () => PromptRenamePad(pad));
        DockPanel.SetDock(editBtn, Dock.Right);

        var emojiBadge = new Border
        {
            Width = 34, Height = 34, CornerRadius = new CornerRadius(8),
            Background = BrushFromHex("#1FF5C842"),
            BorderBrush = BrushFromHex("#44F5C842"),
            BorderThickness = new Thickness(1),
            Child = new TextBlock { Text = pad.Emoji, FontSize = 18, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        };
        topRow.Children.Add(delBtn);
        topRow.Children.Add(editBtn);
        topRow.Children.Add(emojiBadge);

        // Bottom row: Volume mini-slider + hotkey chip
        var bottomStack = new StackPanel();
        DockPanel.SetDock(bottomStack, Dock.Bottom);

        var hkRow = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
        bool hasHk = !string.IsNullOrEmpty(pad.Hotkey);
        var hkBtn = new Button
        {
            Content = hasHk ? $"⌨️ {pad.Hotkey}" : "⌨️ Atalho",
            FontSize = 10.5,
            Padding = new Thickness(7, 2, 7, 2),
            Background = BrushFromHex(hasHk ? "#24F5C842" : "#1B1712"),
            Foreground = BrushFromHex(hasHk ? "#F5C842" : "#A89C8B"),
            BorderBrush = BrushFromHex(hasHk ? "#4DF5C842" : "#332C23"),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            ToolTip = "Clique para definir atalho global de teclado"
        };
        hkBtn.Click += (_, ev) =>
        {
            ev.Handled = true;
            BeginHotkeyCapture($"Som \"{pad.Name}\"", combo =>
            {
                pad.Hotkey = combo;
                SaveConfigSafe();
                RenderSoundPads();
            });
        };
        hkRow.Children.Add(hkBtn);

        var volSlider = new Slider
        {
            Minimum = 0, Maximum = 1.6, Value = pad.Volume,
            Height = 18, ToolTip = "Volume individual deste som"
        };
        volSlider.PreviewMouseLeftButtonDown += (_, ev) => ev.Handled = false;
        volSlider.ValueChanged += (_, _) =>
        {
            pad.Volume = (float)volSlider.Value;
            SaveConfigSafe();
        };

        bottomStack.Children.Add(hkRow);
        bottomStack.Children.Add(volSlider);

        var titleBlock = new TextBlock
        {
            Text = pad.Name,
            FontSize = 13.5,
            FontWeight = FontWeights.Bold,
            Foreground = BrushFromHex("#F4EDE1"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 2)
        };

        root.Children.Add(topRow);
        root.Children.Add(bottomStack);
        root.Children.Add(titleBlock);
        card.Child = root;

        card.MouseLeftButtonUp += (_, ev) =>
        {
            if (ev.OriginalSource is DependencyObject dep && IsInsideInteractiveChild(dep, card)) return;
            PlaySoundPad(pad);
        };
        card.MouseEnter += (_, _) =>
        {
            card.Background = BrushFromHex("#2C261E");
            if (!_audio.GetPlayingSoundIds().Contains(pad.Id))
                card.BorderBrush = BrushFromHex("#4A4033");
        };
        card.MouseLeave += (_, _) =>
        {
            card.Background = BrushFromHex("#241F18");
            if (!_audio.GetPlayingSoundIds().Contains(pad.Id))
                card.BorderBrush = BrushFromHex("#332C23");
        };

        _padCardBorders[pad.Id] = card;
        return card;
    }

    private void PlaySoundPad(SoundPad pad)
    {
        var cached = _store.GetOrLoadSound(pad.FilePath);
        if (cached == null)
        {
            MessageBox.Show($"Não foi possível carregar o áudio:\n{pad.FilePath}", "BananaDesk", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _audio.TriggerSound(pad.Id, cached.Stereo48k, pad.Volume);
    }

    private void PromptRenamePad(SoundPad pad)
    {
        var dlg = CreateThemedDialog("Editar Som — BananaDesk", 360);
        var sp = new StackPanel { Margin = new Thickness(16) };
        sp.Children.Add(new TextBlock { Text = "Nome do som:", Foreground = BrushFromHex("#B5A893"), Margin = new Thickness(0, 0, 0, 4) });
        var nameBox = new TextBox { Text = pad.Name, Margin = new Thickness(0, 0, 0, 10) };
        sp.Children.Add(nameBox);

        var row = new DockPanel();
        var emojiBox = new TextBox { Text = pad.Emoji, Width = 64, Margin = new Thickness(0, 0, 10, 0), ToolTip = "Emoji" };
        var okBtn = new Button { Content = "Salvar", Style = (Style)FindResource("BananaButton") };
        okBtn.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(nameBox.Text)) pad.Name = nameBox.Text.Trim();
            if (!string.IsNullOrWhiteSpace(emojiBox.Text)) pad.Emoji = emojiBox.Text.Trim();
            dlg.DialogResult = true;
        };
        DockPanel.SetDock(emojiBox, Dock.Left);
        row.Children.Add(emojiBox);
        row.Children.Add(okBtn);
        sp.Children.Add(row);
        dlg.Content = sp;

        if (dlg.ShowDialog() == true)
        {
            SaveConfigSafe();
            RenderSoundPads();
        }
    }

    // --- Voicebox & Voice Lab ---

    private void RenderVoicePresets()
    {
        VoicePresetsPanel.Children.Clear();
        IEnumerable<VoicePreset> all = BuiltInPresets.All.Concat(_config.CustomPresets);

        foreach (var preset in all)
        {
            bool active = preset.Id == _config.ActivePresetId;
            var card = new Border
            {
                Width = 170, Height = 114, Margin = new Thickness(0, 0, 12, 12),
                CornerRadius = new CornerRadius(12),
                Background = BrushFromHex(active ? "#2A2316" : "#241F18"),
                BorderBrush = BrushFromHex(active ? "#F5C842" : "#332C23"),
                BorderThickness = new Thickness(active ? 1.8 : 1.2),
                Padding = new Thickness(12, 10, 12, 10),
                Cursor = Cursors.Hand
            };

            var stack = new StackPanel();
            var top = new DockPanel();
            if (!preset.IsBuiltIn)
            {
                var del = MakeTinyIconBtn("✕", "Remover preset customizado", () =>
                {
                    _config.CustomPresets.Remove(preset);
                    if (_config.ActivePresetId == preset.Id) SelectPreset(BuiltInPresets.All[0]);
                    else { SaveConfigSafe(); RenderVoicePresets(); }
                });
                DockPanel.SetDock(del, Dock.Right);
                top.Children.Add(del);
            }
            top.Children.Add(new TextBlock { Text = preset.Emoji, FontSize = 23 });

            stack.Children.Add(top);
            stack.Children.Add(new TextBlock
            {
                Text = preset.Name, FontSize = 13.5, FontWeight = FontWeights.Bold,
                Foreground = BrushFromHex(active ? "#F5C842" : "#F4EDE1"), Margin = new Thickness(0, 6, 0, 2),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            stack.Children.Add(new TextBlock
            {
                Text = preset.Description, FontSize = 11, Foreground = BrushFromHex("#A89C8B"),
                TextWrapping = TextWrapping.Wrap, MaxHeight = 32
            });

            card.Child = stack;
            card.MouseEnter += (_, _) => { if (!active) { card.Background = BrushFromHex("#2C261E"); card.BorderBrush = BrushFromHex("#4A4033"); } };
            card.MouseLeave += (_, _) => { if (!active) { card.Background = BrushFromHex("#241F18"); card.BorderBrush = BrushFromHex("#332C23"); } };
            card.MouseLeftButtonUp += (_, ev) =>
            {
                if (ev.OriginalSource is DependencyObject dep && IsInsideInteractiveChild(dep, card)) return;
                SelectPreset(preset);
            };
            VoicePresetsPanel.Children.Add(card);
        }
    }

    private void SelectPreset(VoicePreset preset)
    {
        _config.ActivePresetId = preset.Id;
        _config.ActiveParams = preset.Params.Clone();
        _config.VoiceChangerEnabled = true;
        ToggleFxBtn.IsChecked = true;

        _audio.Dsp.Reset();
        SyncAudioFlags();
        SyncVoiceLabFromParams(_config.ActiveParams);
        UpdateActivePresetBadge();
        RenderVoicePresets();
        SaveConfigSafe();
    }

    private void BuildVoiceLabSliders()
    {
        VoiceLabSliders.Children.Clear();
        _labSliders.Clear();

        void AddSlider(string key, string label, double min, double max, string unit, Func<VoiceEffectParams, double> get, Action<VoiceEffectParams, double> set)
        {
            var container = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            var header = new DockPanel { Margin = new Thickness(0, 0, 0, 2) };
            var valLbl = new TextBlock { FontSize = 11.5, FontWeight = FontWeights.Bold, Foreground = BrushFromHex("#F5C842") };
            DockPanel.SetDock(valLbl, Dock.Right);
            header.Children.Add(valLbl);
            header.Children.Add(new TextBlock { Text = label, FontSize = 12, Foreground = BrushFromHex("#B5A893") });

            var slider = new Slider { Minimum = min, Maximum = max };
            slider.ValueChanged += (_, _) =>
            {
                valLbl.Text = unit == "%" ? $"{slider.Value * 100:0}%" : $"{slider.Value:0.#}{unit}";
                if (_isInitializing) return;
                set(_config.ActiveParams, slider.Value);
                _audio.Dsp.UpdateParams(_config.ActiveParams);
                SaveConfigSafe();
            };

            container.Children.Add(header);
            container.Children.Add(slider);
            VoiceLabSliders.Children.Add(container);
            _labSliders[key] = (slider, valLbl);
        }

        AddSlider("pitch", "🎵 Tom (Pitch)", -12, 12, " st", p => p.PitchSemitones, (p, v) => p.PitchSemitones = (float)v);
        AddSlider("sub", "👹 Sub-Oitava (Demônio)", 0, 1, "%", p => p.SubOctaveMix, (p, v) => p.SubOctaveMix = (float)v);
        AddSlider("robotMix", "🤖 Robô (Intensidade)", 0, 1, "%", p => p.RobotMix, (p, v) => p.RobotMix = (float)v);
        AddSlider("robotHz", "🤖 Robô (Frequência)", 35, 180, " Hz", p => p.RobotFreqHz, (p, v) => p.RobotFreqHz = (float)v);
        AddSlider("radioMix", "📻 Rádio / Walkie-Talkie", 0, 1, "%", p => p.RadioMix, (p, v) => p.RadioMix = (float)v);
        AddSlider("radioNoise", "📻 Chiado de Rádio", 0, 0.12, "%", p => p.RadioNoise, (p, v) => p.RadioNoise = (float)v);
        AddSlider("reverbMix", "🏔️ Caverna (Reverb)", 0, 1, "%", p => p.ReverbMix, (p, v) => p.ReverbMix = (float)v);
        AddSlider("reverbSize", "🏔️ Tamanho da Sala", 0.2, 0.95, "%", p => p.ReverbRoomSize, (p, v) => p.ReverbRoomSize = (float)v);
        AddSlider("echoMix", "📢 Eco (Mix)", 0, 1, "%", p => p.EchoMix, (p, v) => p.EchoMix = (float)v);
        AddSlider("echoMs", "📢 Eco (Tempo)", 60, 550, " ms", p => p.EchoMs, (p, v) => p.EchoMs = (float)v);
        AddSlider("bass", "💥 Grave (Bass Boost)", 0, 20, " dB", p => p.BassBoostDb, (p, v) => p.BassBoostDb = (float)v);
        AddSlider("drive", "💥 Estourado (Distorção)", 0, 1, "%", p => p.DistortionDrive, (p, v) => p.DistortionDrive = (float)v);
        AddSlider("alien", "👽 Alien / Fantasma", 0, 1, "%", p => p.AlienMix, (p, v) => p.AlienMix = (float)v);
        AddSlider("bitMix", "👾 8-Bit Retro", 0, 1, "%", p => p.BitcrushMix, (p, v) => p.BitcrushMix = (float)v);
        AddSlider("bitDs", "👾 8-Bit Downsample", 1, 14, "x", p => p.BitcrushDownsample, (p, v) => p.BitcrushDownsample = Math.Max(1, (int)Math.Round(v)));
    }

    private void SyncVoiceLabFromParams(VoiceEffectParams p)
    {
        bool prev = _isInitializing;
        _isInitializing = true;
        _labSliders["pitch"].Slider.Value = p.PitchSemitones;
        _labSliders["sub"].Slider.Value = p.SubOctaveMix;
        _labSliders["robotMix"].Slider.Value = p.RobotMix;
        _labSliders["robotHz"].Slider.Value = p.RobotFreqHz;
        _labSliders["radioMix"].Slider.Value = p.RadioMix;
        _labSliders["radioNoise"].Slider.Value = p.RadioNoise;
        _labSliders["reverbMix"].Slider.Value = p.ReverbMix;
        _labSliders["reverbSize"].Slider.Value = p.ReverbRoomSize;
        _labSliders["echoMix"].Slider.Value = p.EchoMix;
        _labSliders["echoMs"].Slider.Value = p.EchoMs;
        _labSliders["bass"].Slider.Value = p.BassBoostDb;
        _labSliders["drive"].Slider.Value = p.DistortionDrive;
        _labSliders["alien"].Slider.Value = p.AlienMix;
        _labSliders["bitMix"].Slider.Value = p.BitcrushMix;
        _labSliders["bitDs"].Slider.Value = Math.Clamp(p.BitcrushDownsample, 1, 14);
        _isInitializing = prev;
    }

    private void UpdateActivePresetBadge()
    {
        if (_aiVoice.IsLiveActive && _config.VoiceChangerEnabled)
        {
            var ai = _config.AiVoices.FirstOrDefault(v => v.Id == _config.ActiveAiVoiceId);
            ActivePresetBadge.Text = $"🧬 IA: {ai?.Name ?? "Clone"}";
            ActivePresetBadge.Foreground = BrushFromHex("#8DBF6A");
            return;
        }
        ActivePresetBadge.Foreground = BrushFromHex("#F5C842");
        var preset = BuiltInPresets.All.Concat(_config.CustomPresets)
            .FirstOrDefault(p => p.Id == _config.ActivePresetId);
        ActivePresetBadge.Text = _config.VoiceChangerEnabled
            ? (preset != null ? $"{preset.Emoji} {preset.Name}" : "Custom")
            : "Modulador OFF";
    }

    // --- Phase 2: Local Zero-Shot AI Voice Cloning (Seed-VC GPU) ---

    private void SyncAiSlidersFromConfig()
    {
        bool prev = _isInitializing;
        _isInitializing = true;
        string mode = _config.AiQualityMode is "ultra" or "hd" or "fast" ? _config.AiQualityMode : "ultra";
        _config.AiQualityMode = mode;
        BtnQualityUltra.IsChecked = mode == "ultra";
        BtnQualityHd.IsChecked = mode == "hd";
        BtnQualityFast.IsChecked = mode == "fast";
        _config.AiPitchShift = Math.Clamp(_config.AiPitchShift, -12f, 12f);
        _config.AiDiffusionSteps = Math.Clamp(_config.AiDiffusionSteps, 4, 24);
        _config.AiBlockTimeSec = Math.Clamp(_config.AiBlockTimeSec, 0.26f, 1.30f);
        _config.AiCfgRate = Math.Clamp(_config.AiCfgRate, 0.30f, 0.85f);
        _config.AiMaxPromptSec = Math.Clamp(_config.AiMaxPromptSec, 2.0f, 10.0f);
        AiAutoF0Check.IsChecked = _config.AiAutoF0;
        AiPitchSlider.Value = _config.AiPitchShift;
        AiStepsSlider.Value = _config.AiDiffusionSteps;
        AiBlockSlider.Value = _config.AiBlockTimeSec;
        AiCfgSlider.Value = _config.AiCfgRate;
        AiPromptSlider.Value = _config.AiMaxPromptSec;
        AiPitchLabel.Text = $"{_config.AiPitchShift:+0;-0;0} st";
        AiStepsLabel.Text = $"{_config.AiDiffusionSteps}";
        AiBlockLabel.Text = $"{_config.AiBlockTimeSec:0.00}s";
        AiCfgLabel.Text = $"{_config.AiCfgRate:0.00}";
        AiPromptLabel.Text = $"{_config.AiMaxPromptSec:0.0}s";
        _isInitializing = prev;
    }

    private void RenderAiVoices()
    {
        AiVoicesPanel.Children.Clear();
        if (string.IsNullOrEmpty(_config.ActiveAiVoiceId) && _config.AiVoices.Count > 0)
            _config.ActiveAiVoiceId = _config.AiVoices[0].Id;

        foreach (var voice in _config.AiVoices)
        {
            bool selected = voice.Id == _config.ActiveAiVoiceId;
            var card = new Border
            {
                Width = 190, Height = 126, Margin = new Thickness(0, 0, 12, 12),
                CornerRadius = new CornerRadius(12),
                Background = BrushFromHex(selected ? "#2A2316" : "#241F18"),
                BorderBrush = BrushFromHex(selected ? "#F5C842" : "#332C23"),
                BorderThickness = new Thickness(selected ? 1.8 : 1.2),
                Padding = new Thickness(12, 10, 12, 10),
                Cursor = Cursors.Hand
            };

            var root = new DockPanel();
            var top = new DockPanel();
            DockPanel.SetDock(top, Dock.Top);

            if (!voice.IsBuiltIn)
            {
                var del = MakeTinyIconBtn("✕", "Remover voz clonada", () =>
                {
                    _config.AiVoices.Remove(voice);
                    if (_config.ActiveAiVoiceId == voice.Id) _config.ActiveAiVoiceId = _config.AiVoices.FirstOrDefault()?.Id;
                    SaveConfigSafe();
                    RenderAiVoices();
                });
                DockPanel.SetDock(del, Dock.Right);
                top.Children.Add(del);
            }

            var previewBtn = MakeTinyIconBtn("▶", "Ouvir voz de referência", () =>
            {
                var cached = _store.GetOrLoadSound(voice.ReferenceWavPath);
                if (cached != null) _audio.TriggerSound("ai_prev_" + voice.Id, cached.Stereo48k, 0.9f);
            });
            DockPanel.SetDock(previewBtn, Dock.Right);
            top.Children.Add(previewBtn);

            var badge = new Border
            {
                Width = 34, Height = 34, CornerRadius = new CornerRadius(8),
                Background = BrushFromHex("#1FF5C842"),
                BorderBrush = BrushFromHex("#44F5C842"),
                BorderThickness = new Thickness(1),
                Child = new TextBlock { Text = voice.Emoji, FontSize = 18, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            };
            top.Children.Add(badge);

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
            info.Children.Add(new TextBlock
            {
                Text = voice.Name, FontSize = 13.5, FontWeight = FontWeights.Bold,
                Foreground = BrushFromHex(selected ? "#F5C842" : "#F4EDE1"), TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 6, 0, 2)
            });
            info.Children.Add(new TextBlock
            {
                Text = voice.Description, FontSize = 11, Foreground = BrushFromHex("#A89C8B"),
                TextWrapping = TextWrapping.Wrap, MaxHeight = 32
            });

            root.Children.Add(top);
            root.Children.Add(info);
            card.Child = root;

            card.MouseEnter += (_, _) => { if (!selected) { card.Background = BrushFromHex("#2C261E"); card.BorderBrush = BrushFromHex("#4A4033"); } };
            card.MouseLeave += (_, _) => { if (!selected) { card.Background = BrushFromHex("#241F18"); card.BorderBrush = BrushFromHex("#332C23"); } };
            card.MouseLeftButtonUp += async (_, ev) =>
            {
                if (ev.OriginalSource is DependencyObject dep && IsInsideInteractiveChild(dep, card)) return;
                await SelectAiVoiceAsync(voice);
            };
            AiVoicesPanel.Children.Add(card);
        }
    }

    private async Task SelectAiVoiceAsync(AiVoiceProfile voice)
    {
        _config.ActiveAiVoiceId = voice.Id;
        SaveConfigSafe();
        RenderAiVoices();
        UpdateActivePresetBadge();

        if (_aiVoice.IsRunning)
        {
            UpdateAiStatusUi($"Carregando timbre \"{voice.Name}\" na GPU...");
            var (ok, err) = await _aiVoice.SetReferenceAsync(
                voice.ReferenceWavPath, _config.AiDiffusionSteps, _config.AiCfgRate,
                _config.AiBlockTimeSec, _config.AiMaxPromptSec, _config.NoiseGateThresholdDb,
                _config.AiAutoF0, _config.AiPitchShift);
            if (!ok)
                MessageBox.Show($"Erro ao carregar voz clonada:\n{err}", "BananaDesk IA", MessageBoxButton.OK, MessageBoxImage.Warning);
            UpdateActivePresetBadge();
        }
    }

    private async void AiPowerBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_aiBusy) return;
        if (_aiVoice.IsRunning)
        {
            _aiVoice.StopEngine();
            AiLiveToggle.IsChecked = false;
            AiLiveToggle.Content = "🗣️ Voz IA Ao Vivo: OFF";
            AiPowerBtn.Style = (Style)FindResource("BananaButton");
            AiPowerBtn.Content = "⚡ Ligar Motor IA (GPU)";
            UpdateAiStatusUi(_aiVoice.StatusMessage);
            UpdateActivePresetBadge();
            return;
        }
        await EnsureAiEngineStartedAsync();
    }

    private async Task<bool> EnsureAiEngineStartedAsync()
    {
        string mode = _config.AiQualityMode is "ultra" or "hd" or "fast" ? _config.AiQualityMode : "ultra";
        if (_aiVoice.IsRunning && _aiVoice.LoadedQuality == mode) return true;

        // 1. If optional AI module isn't installed yet (ultra-lightweight base install!), offer 1-click install
        if (!AiVoiceStage.IsAiModuleInstalled())
        {
            bool installOk = await PromptAndInstallAiModuleAsync();
            if (!installOk) return false;
        }

        // 2. Smart Hardware / Performance Warning before spinning up GPU AI
        if (!_config.AiWarningDismissed && !_aiWarningAcceptedThisSession)
        {
            var choice = ShowAiHardwareWarningDialog(mode);
            if (choice == "cancel") return false;
            if (choice == "fast")
            {
                mode = "fast";
                _config.AiQualityMode = "fast";
                ApplyModeRecommendedDefaults("fast");
            }
            _aiWarningAcceptedThisSession = true;
        }

        _aiBusy = true;
        AiPowerBtn.IsEnabled = false;
        AiLiveToggle.IsEnabled = false;
        AiPowerBtn.Content = mode == "ultra" ? "⏳ Carregando Ultra 44k (~18s)..." : "⏳ Carregando GPU (~12s)...";
        AiStatusDot.Fill = BrushFromHex("#F5C842");

        var (ok, msg) = await _aiVoice.StartEngineAsync(mode);
        _aiBusy = false;
        AiPowerBtn.IsEnabled = true;
        AiLiveToggle.IsEnabled = true;

        if (!ok)
        {
            AiPowerBtn.Style = (Style)FindResource("BananaButton");
            AiPowerBtn.Content = "⚡ Ligar Motor IA (GPU)";
            AiStatusDot.Fill = BrushFromHex("#E7654F");
            MessageBox.Show(msg, "BananaDesk IA", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        AiPowerBtn.Style = (Style)FindResource("DangerButton");
        AiPowerBtn.Content = "⏹ Desligar Motor IA (Liberar GPU)";

        var active = _config.AiVoices.FirstOrDefault(v => v.Id == _config.ActiveAiVoiceId) ?? _config.AiVoices.FirstOrDefault();
        if (active != null)
        {
            await _aiVoice.SetReferenceAsync(
                active.ReferenceWavPath, _config.AiDiffusionSteps, _config.AiCfgRate,
                _config.AiBlockTimeSec, _config.AiMaxPromptSec, _config.NoiseGateThresholdDb,
                _config.AiAutoF0, _config.AiPitchShift);
        }
        UpdateAiStatusUi(_aiVoice.StatusMessage);
        return true;
    }

    private string ShowAiHardwareWarningDialog(string mode)
    {
        var hw = _hwProfile ?? new HardwareProfile("GPU não verificada", 0, false, 8, HardwareTier.CpuOnly);
        string result = "cancel";

        var dlg = CreateThemedDialog("Aviso de Desempenho — Motor IA do BananaDesk", 520);

        var root = new StackPanel { Margin = new Thickness(20) };
        root.Children.Add(new TextBlock
        {
            Text = "⚡ Ativar Clonagem de Voz por IA?",
            FontSize = 17, FontWeight = FontWeights.Bold, Foreground = BrushFromHex("#F5C842"),
            Margin = new Thickness(0, 0, 0, 8)
        });
        root.Children.Add(new TextBlock
        {
            Text = "O BananaDesk normal (Soundboard + Voicebox) é super leve e quase não usa seu PC.\n\n" +
                   "Ao ligar o Motor IA, o app passa a usar sua placa de vídeo (GPU) e memória RAM em tempo real. " +
                   "Dependendo do seu hardware, isso pode reduzir FPS ou gerar travamentos em jogos e aplicativos pesados.\n\n" +
                   "Você pode clicar em \"Desligar Motor IA\" a qualquer hora para liberar 100% da GPU imediatamente.",
            FontSize = 12.5, Foreground = BrushFromHex("#F4EDE1"), TextWrapping = TextWrapping.Wrap, LineHeight = 18
        });

        var hwBox = new Border
        {
            Background = BrushFromHex("#241F18"),
            BorderBrush = BrushFromHex(hw.HasNvidiaCuda ? "#4DF5C842" : "#5CE7654F"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(11, 8, 11, 8),
            Margin = new Thickness(0, 12, 0, 10)
        };
        string recText = hw.HasNvidiaCuda
            ? $"Modo selecionado: {mode.ToUpper()} • Recomendado p/ seu PC: {hw.RecommendedMode.ToUpper()}"
            : "Sem GPU NVIDIA CUDA — modo ao vivo será pesado na CPU; prefira o modo Rápido ou Clonar Frase → Soundboard.";
        var hwStack = new StackPanel();
        hwStack.Children.Add(new TextBlock { Text = hw.SummaryBadge, FontSize = 11.5, FontWeight = FontWeights.Bold, Foreground = BrushFromHex(hw.HasNvidiaCuda ? "#8DBF6A" : "#F3A395") });
        hwStack.Children.Add(new TextBlock { Text = recText, FontSize = 11, Foreground = BrushFromHex("#B5A893"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
        hwBox.Child = hwStack;
        root.Children.Add(hwBox);

        var dontShow = new CheckBox { Content = "Não mostrar este aviso novamente", Margin = new Thickness(0, 0, 0, 14) };
        root.Children.Add(dontShow);

        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var btnCancel = new Button { Content = "Cancelar", Style = (Style)FindResource("PillButton"), Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        btnCancel.Click += (_, _) => { result = "cancel"; dlg.Close(); };

        var btnFast = new Button { Content = "⚡ Usar Modo Rápido", Style = (Style)FindResource("PillButton"), Margin = new Thickness(0, 0, 8, 0) };
        btnFast.Click += (_, _) => { result = "fast"; dlg.Close(); };

        var btnGo = new Button { Content = "Ligar IA Agora", Style = (Style)FindResource("BananaButton"), IsDefault = true };
        btnGo.Click += (_, _) => { result = "continue"; dlg.Close(); };

        btnRow.Children.Add(btnCancel);
        if (mode != "fast") btnRow.Children.Add(btnFast);
        btnRow.Children.Add(btnGo);
        root.Children.Add(btnRow);

        dlg.Content = root;
        dlg.ShowDialog();

        if (result != "cancel" && dontShow.IsChecked == true)
        {
            _config.AiWarningDismissed = true;
            SaveConfigSafe();
        }
        return result;
    }

    private async Task<bool> PromptAndInstallAiModuleAsync()
    {
        var ask = MessageBox.Show(
            "Para manter o BananaDesk super leve (~2 MB), o Módulo de Voz IA é opcional e ainda não foi baixado neste PC.\n\n" +
            "Deseja baixar e instalar o Módulo IA agora? (Gratuito, ~2.8 GB uma única vez, roda 100% local no seu PC).\n\n" +
            "⚠️ Aviso: usar IA ao vivo exige GPU/RAM e pode reduzir FPS em jogos pesados.",
            "BananaDesk — Instalar Módulo IA Opcional",
            MessageBoxButton.YesNo, MessageBoxImage.Information);
        if (ask != MessageBoxResult.Yes) return false;

        _aiBusy = true;
        AiPowerBtn.IsEnabled = false;
        AiLiveToggle.IsEnabled = false;
        AiPowerBtn.Content = "⬇️ Instalando Módulo IA...";
        AiStatusDot.Fill = BrushFromHex("#F5C842");

        var (ok, msg) = await _aiVoice.InstallAiModuleAsync(
            line => Dispatcher.BeginInvoke(() => AiStatusLabel.Text = line));

        _aiBusy = false;
        AiPowerBtn.IsEnabled = true;
        AiLiveToggle.IsEnabled = true;

        if (!ok)
        {
            AiPowerBtn.Style = (Style)FindResource("BananaButton");
            AiPowerBtn.Content = "⚡ Ligar Motor IA (GPU)";
            AiStatusDot.Fill = BrushFromHex("#E7654F");
            MessageBox.Show(msg, "BananaDesk IA", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        // Refresh built-in starter voices now that Seed-VC examples exist
        _config = _store.LoadOrCreateConfig();
        RenderAiVoices();
        return true;
    }

    private void UpdateAiPerfWarningUi()
    {
        if (AiPerfWarningBanner == null || AiPerfWarningText == null) return;
        string mode = _config.AiQualityMode is "ultra" or "hd" or "fast" ? _config.AiQualityMode : "ultra";
        var hw = _hwProfile ?? new HardwareProfile("GPU padrão", 6144, true, 16, HardwareTier.HighGpu);
        var (isHeavy, isCritical, msg) = hw.EvaluateAiConfig(mode, _config.AiDiffusionSteps, _config.AiMaxPromptSec);

        if (!isHeavy || string.IsNullOrEmpty(msg))
        {
            AiPerfWarningBanner.Visibility = Visibility.Collapsed;
            return;
        }
        AiPerfWarningBanner.Visibility = Visibility.Visible;
        AiPerfWarningBanner.Background = BrushFromHex(isCritical ? "#281715" : "#2A2213");
        AiPerfWarningBanner.BorderBrush = BrushFromHex(isCritical ? "#88E7654F" : "#66F5C842");
        AiPerfWarningText.Foreground = BrushFromHex(isCritical ? "#F3A395" : "#F5C842");
        AiPerfWarningText.Text = msg;
    }

    private async void AiLiveToggle_Click(object sender, RoutedEventArgs e)
    {
        bool wantOn = AiLiveToggle.IsChecked == true;
        if (!wantOn)
        {
            _aiVoice.IsLiveActive = false;
            AiLiveToggle.Content = "🗣️ Voz IA Ao Vivo: OFF";
            UpdateActivePresetBadge();
            return;
        }

        AiLiveToggle.IsEnabled = false;
        bool started = await EnsureAiEngineStartedAsync();
        AiLiveToggle.IsEnabled = true;

        if (!started)
        {
            AiLiveToggle.IsChecked = false;
            AiLiveToggle.Content = "🗣️ Voz IA Ao Vivo: OFF";
            return;
        }

        var active = _config.AiVoices.FirstOrDefault(v => v.Id == _config.ActiveAiVoiceId) ?? _config.AiVoices.FirstOrDefault();
        if (active == null)
        {
            AiLiveToggle.IsChecked = false;
            MessageBox.Show("Importe ou selecione uma voz clonada primeiro.", "BananaDesk IA", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (_aiVoice.LoadedReferencePath != active.ReferenceWavPath)
        {
            var (ok, err) = await _aiVoice.SetReferenceAsync(
                active.ReferenceWavPath, _config.AiDiffusionSteps, _config.AiCfgRate,
                _config.AiBlockTimeSec, _config.AiMaxPromptSec, _config.NoiseGateThresholdDb,
                _config.AiAutoF0, _config.AiPitchShift);
            if (!ok)
            {
                AiLiveToggle.IsChecked = false;
                MessageBox.Show($"Erro ao ativar voz clonada:\n{err}", "BananaDesk IA", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        // Ensure VoiceChanger master toggle is ON so DspEngine invokes ExternalAiStage
        _config.VoiceChangerEnabled = true;
        ToggleFxBtn.IsChecked = true;
        _audio.Dsp.VoiceChangerEnabled = true;

        _aiVoice.IsLiveActive = true;
        AiLiveToggle.Content = $"🗣️ Voz IA Ao Vivo: ON";
        UpdateActivePresetBadge();
    }

    private void UpdateAiStatusUi(string msg)
    {
        AiStatusLabel.Text = msg;
        if (_aiVoice.IsRunning)
        {
            AiStatusDot.Fill = BrushFromHex(_aiVoice.IsLiveActive ? "#8DBF6A" : "#F5C842");
            AiPowerBtn.Style = (Style)FindResource("DangerButton");
            AiPowerBtn.Content = "⏹ Desligar Motor IA (Liberar GPU)";
        }
        else if (!_aiBusy)
        {
            AiStatusDot.Fill = BrushFromHex("#4A4033");
            AiPowerBtn.Style = (Style)FindResource("BananaButton");
            AiPowerBtn.Content = "⚡ Ligar Motor IA (GPU)";
        }
    }

    private void AiParamSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (AiStepsSlider == null || AiBlockSlider == null || AiCfgSlider == null || AiPromptSlider == null
            || AiPitchSlider == null || AiStepsLabel == null || AiBlockLabel == null || AiCfgLabel == null
            || AiPromptLabel == null || AiPitchLabel == null)
            return;

        _config.AiPitchShift = (float)Math.Round(AiPitchSlider.Value, 1);
        _config.AiDiffusionSteps = (int)Math.Round(AiStepsSlider.Value);
        _config.AiBlockTimeSec = (float)Math.Round(AiBlockSlider.Value, 2);
        _config.AiCfgRate = (float)Math.Round(AiCfgSlider.Value, 2);
        _config.AiMaxPromptSec = (float)Math.Round(AiPromptSlider.Value, 1);

        AiPitchLabel.Text = $"{_config.AiPitchShift:+0;-0;0} st";
        AiStepsLabel.Text = $"{_config.AiDiffusionSteps}";
        AiBlockLabel.Text = $"{_config.AiBlockTimeSec:0.00}s";
        AiCfgLabel.Text = $"{_config.AiCfgRate:0.00}";
        AiPromptLabel.Text = $"{_config.AiMaxPromptSec:0.0}s";
        UpdateAiPerfWarningUi();

        if (_isInitializing) return;
        SaveConfigSafe();
        if (_aiVoice.IsRunning)
        {
            _ = _aiVoice.UpdateParamsAsync(
                _config.AiDiffusionSteps, _config.AiCfgRate, _config.AiBlockTimeSec,
                _config.NoiseGateThresholdDb, _config.AiAutoF0, _config.AiPitchShift);
        }
    }

    private void AiAutoF0Check_Click(object sender, RoutedEventArgs e)
    {
        _config.AiAutoF0 = AiAutoF0Check.IsChecked == true;
        SaveConfigSafe();
        if (_aiVoice.IsRunning)
        {
            _ = _aiVoice.UpdateParamsAsync(
                _config.AiDiffusionSteps, _config.AiCfgRate, _config.AiBlockTimeSec,
                _config.NoiseGateThresholdDb, _config.AiAutoF0, _config.AiPitchShift);
        }
    }

    private async void AiQualityMode_Click(object sender, RoutedEventArgs e)
    {
        if (_aiBusy) { SyncAiSlidersFromConfig(); return; }
        string nextMode = sender == BtnQualityUltra ? "ultra" : sender == BtnQualityHd ? "hd" : "fast";
        bool changed = !string.Equals(_config.AiQualityMode, nextMode, StringComparison.OrdinalIgnoreCase);
        _config.AiQualityMode = nextMode;
        ApplyModeRecommendedDefaults(nextMode);

        if (changed && _aiVoice.IsRunning)
        {
            bool wasLive = _aiVoice.IsLiveActive;
            _aiVoice.StopEngine();
            bool ok = await EnsureAiEngineStartedAsync();
            if (ok && wasLive)
            {
                _aiVoice.IsLiveActive = true;
                AiLiveToggle.IsChecked = true;
                AiLiveToggle.Content = "🗣️ Voz IA Ao Vivo: ON";
                UpdateActivePresetBadge();
            }
        }
    }

    private void ApplyModeRecommendedDefaults(string mode)
    {
        if (mode == "ultra")
        {
            _config.AiDiffusionSteps = 14;
            _config.AiBlockTimeSec = 0.90f;
            _config.AiCfgRate = 0.65f;
            _config.AiMaxPromptSec = 6.0f;
            _config.AiAutoF0 = true;
            _config.AiPitchShift = 0f;
        }
        else if (mode == "hd")
        {
            _config.AiDiffusionSteps = 10;
            _config.AiBlockTimeSec = 0.80f;
            _config.AiCfgRate = 0.65f;
            _config.AiMaxPromptSec = 5.0f;
        }
        else
        {
            _config.AiDiffusionSteps = 6;
            _config.AiBlockTimeSec = 0.36f;
            _config.AiCfgRate = 0.55f;
            _config.AiMaxPromptSec = 3.5f;
        }
        SyncAiSlidersFromConfig();
        UpdateAiPerfWarningUi();
        SaveConfigSafe();
        if (_aiVoice.IsRunning)
        {
            var active = _config.AiVoices.FirstOrDefault(v => v.Id == _config.ActiveAiVoiceId);
            if (active != null)
            {
                _ = _aiVoice.SetReferenceAsync(
                    active.ReferenceWavPath, _config.AiDiffusionSteps, _config.AiCfgRate,
                    _config.AiBlockTimeSec, _config.AiMaxPromptSec, _config.NoiseGateThresholdDb,
                    _config.AiAutoF0, _config.AiPitchShift);
            }
            else
            {
                _ = _aiVoice.UpdateParamsAsync(
                    _config.AiDiffusionSteps, _config.AiCfgRate, _config.AiBlockTimeSec,
                    _config.NoiseGateThresholdDb, _config.AiAutoF0, _config.AiPitchShift);
            }
        }
    }

    private void ResetAiNatural_Click(object sender, RoutedEventArgs e)
    {
        string mode = _config.AiQualityMode is "ultra" or "hd" or "fast" ? _config.AiQualityMode : "ultra";
        ApplyModeRecommendedDefaults(mode);
    }

    private void AddAiVoice_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Escolher Áudio ou Vídeo/Live para Clonar (SEM LIMITE de duração!)",
            Filter = "Áudio e Vídeo|*.mp3;*.wav;*.ogg;*.m4a;*.aac;*.wma;*.aiff;*.flac;*.mp4;*.mov;*.mkv;*.avi;*.webm|Todos os arquivos|*.*",
            Multiselect = true
        };
        if (dlg.ShowDialog() == true)
            ImportAiVoiceFiles(dlg.FileNames);
    }

    private async void ImportAiVoiceFiles(IEnumerable<string> paths)
    {
        var list = paths.Where(p => SupportedCloneExts.Contains(Path.GetExtension(p))).ToList();
        if (list.Count == 0) return;

        BtnAddAiVoice.IsEnabled = false;
        BtnAddAiVoice.Content = "⏳ Analisando áudio/live...";
        AiVoiceProfile? lastAdded = null;
        var errors = new List<string>();

        foreach (string path in list)
        {
            try
            {
                var profile = await Task.Run(() => _store.ImportAiVoiceReference(
                    path,
                    onProgress: msg => Dispatcher.BeginInvoke(() => AiStatusLabel.Text = msg)));
                _config.AiVoices.Add(profile);
                lastAdded = profile;
            }
            catch (Exception ex)
            {
                errors.Add($"{Path.GetFileName(path)}: {ex.Message}");
            }
        }

        BtnAddAiVoice.IsEnabled = true;
        BtnAddAiVoice.Content = "+ Clonar Áudio / Live (Sem Limite)";

        if (lastAdded != null)
        {
            SaveConfigSafe();
            await SelectAiVoiceAsync(lastAdded);
            NavAiVoices.IsChecked = true;
            AiStatusLabel.Text = $"✅ Voz \"{lastAdded.Name}\" minerada e pronta ({lastAdded.Description})!";
        }
        if (errors.Count > 0)
            MessageBox.Show("Erro ao clonar arquivo(s):\n" + string.Join("\n", errors), "BananaDesk IA", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private async void RecordAiRef_Click(object sender, RoutedEventArgs e)
    {
        if (_audio.IsRecordingClip && _recTargetMode == "ref")
        {
            string outWav = Path.Combine(_store.AiVoicesDir, $"mic_clone_{DateTime.Now:HHmmss}.wav");
            var (ok, secs) = _audio.StopRecordingClipToWav(outWav);
            _recTargetMode = "";
            BtnRecAiRef.Style = (Style)FindResource("PillButton");
            BtnRecAiRef.Content = "🎙️ Gravar Voz do Mic";

            if (!ok)
            {
                MessageBox.Show("Gravação muito curta. Fale por pelo menos 2 segundos.", "BananaDesk IA", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var profile = new AiVoiceProfile
            {
                Name = $"Clone Mic {DateTime.Now:HH:mm}",
                Emoji = "🎤",
                AccentHex = "#00B0F4",
                ReferenceWavPath = outWav,
                Description = $"Gravado ({secs:0.0}s) • Zero-shot"
            };
            _config.AiVoices.Add(profile);
            SaveConfigSafe();
            await SelectAiVoiceAsync(profile);
            return;
        }

        if (_audio.IsRecordingClip) return;
        _recTargetMode = "ref";
        _audio.StartRecordingClip();
        BtnRecAiRef.Style = (Style)FindResource("DangerButton");
        BtnRecAiRef.Content = "⏹ Parar Gravação (falando...)";
    }

    private void RecordOfflinePhrase_Click(object sender, RoutedEventArgs e)
    {
        if (_audio.IsRecordingClip && _recTargetMode == "phrase")
        {
            string tempWav = Path.Combine(Path.GetTempPath(), $"voxdeck_phrase_{DateTime.Now:HHmmss}.wav");
            var (ok, secs) = _audio.StopRecordingClipToWav(tempWav);
            _recTargetMode = "";
            BtnRecPhrase.Style = (Style)FindResource("PillButton");
            BtnRecPhrase.Content = "🎙️ Gravar Fala";

            if (!ok)
            {
                MessageBox.Show("Gravação muito curta.", "BananaDesk IA", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            _offlineSourceWavPath = tempWav;
            OfflineSourceLabel.Text = $"✅ Fala gravada ({secs:0.1}s) — pronta para clonar!";
            return;
        }

        if (_audio.IsRecordingClip) return;
        _recTargetMode = "phrase";
        _audio.StartRecordingClip();
        BtnRecPhrase.Style = (Style)FindResource("DangerButton");
        BtnRecPhrase.Content = "⏹ Parar Gravação";
    }

    private void PickOfflineSource_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Escolher áudio para transformar na voz clonada",
            Filter = "Arquivos de Áudio|*.mp3;*.wav;*.ogg;*.m4a;*.aac;*.wma;*.aiff|Todos os arquivos|*.*"
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            _offlineSourceWavPath = _store.ConvertAnyAudioToTempMonoWav(dlg.FileName);
            OfflineSourceLabel.Text = $"✅ Origem: {Path.GetFileName(dlg.FileName)}";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Erro ao ler áudio:\n{ex.Message}", "BananaDesk IA", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void RunOfflineClone_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_offlineSourceWavPath) || !File.Exists(_offlineSourceWavPath))
        {
            MessageBox.Show("Grave uma fala ou escolha um áudio de origem primeiro.", "BananaDesk IA", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var voice = _config.AiVoices.FirstOrDefault(v => v.Id == _config.ActiveAiVoiceId);
        if (voice == null)
        {
            MessageBox.Show("Selecione uma voz clonada na lista à esquerda.", "BananaDesk IA", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        BtnRunOfflineClone.IsEnabled = false;
        BtnRunOfflineClone.Content = "⏳ Convertendo na RTX (25 passos)...";

        bool started = await EnsureAiEngineStartedAsync();
        if (!started)
        {
            BtnRunOfflineClone.IsEnabled = true;
            BtnRunOfflineClone.Content = "✨ Converter e Mandar pro Soundboard";
            return;
        }

        string outWav = Path.Combine(_store.SoundsDir, $"clone_{Guid.NewGuid().ToString("N")[..6]}.wav");
        var (ok, secs, err) = await _aiVoice.OfflineCloneAsync(
            _offlineSourceWavPath, voice.ReferenceWavPath, outWav,
            diffusionSteps: 25, cfgRate: _config.AiCfgRate, maxPromptSec: Math.Max(8f, _config.AiMaxPromptSec));

        BtnRunOfflineClone.IsEnabled = true;
        BtnRunOfflineClone.Content = "✨ Converter e Mandar pro Soundboard";

        if (!ok)
        {
            MessageBox.Show($"Falha na clonagem offline:\n{err}", "BananaDesk IA", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var pad = new SoundPad
        {
            Name = $"{voice.Name} ({DateTime.Now:HH:mm})",
            Emoji = voice.Emoji,
            AccentHex = voice.AccentHex,
            FilePath = outWav,
            Volume = 1.0f
        };
        _config.SoundPads.Add(pad);
        SaveConfigSafe();
        RenderSoundPads();

        OfflineSourceLabel.Text = $"🎉 Clonado em {secs:0.1}s e adicionado ao Soundboard!";
        PlaySoundPad(pad);
    }

    // --- Global Hotkey Handling ---

    private void OnGlobalHotkey(string combo)
    {
        if (combo.Equals(_config.HotkeyStopAll, StringComparison.OrdinalIgnoreCase))
        {
            _audio.StopAllSounds();
            return;
        }
        if (combo.Equals(_config.HotkeyToggleFx, StringComparison.OrdinalIgnoreCase))
        {
            ToggleFxBtn.IsChecked = !(ToggleFxBtn.IsChecked == true);
            ToggleFxBtn_Click(this, new RoutedEventArgs());
            return;
        }
        if (combo.Equals(_config.HotkeyToggleMute, StringComparison.OrdinalIgnoreCase))
        {
            ToggleMuteBtn.IsChecked = !(ToggleMuteBtn.IsChecked == true);
            ToggleMuteBtn_Click(this, new RoutedEventArgs());
            return;
        }
        if (combo.Equals(_config.HotkeyToggleHear, StringComparison.OrdinalIgnoreCase))
        {
            ToggleHearBtn.IsChecked = !(ToggleHearBtn.IsChecked == true);
            ToggleHearBtn_Click(this, new RoutedEventArgs());
            return;
        }

        foreach (var pad in _config.SoundPads)
        {
            if (!string.IsNullOrEmpty(pad.Hotkey) &&
                pad.Hotkey.Equals(combo, StringComparison.OrdinalIgnoreCase))
            {
                PlaySoundPad(pad);
            }
        }
    }

    private void BeginHotkeyCapture(string label, Action<string> onCaptured)
    {
        _pendingHotkeyTarget = onCaptured;
        _hotkeys.IsCapturing = true;
        HotkeyCaptureText.Text = $"⌨️ Pressione o atalho para {label} (Esc cancela, Delete remove)...";
        HotkeyCaptureBanner.Visibility = Visibility.Visible;
    }

    private void OnHotkeyCaptured(string combo)
    {
        HotkeyCaptureBanner.Visibility = Visibility.Collapsed;
        var target = _pendingHotkeyTarget;
        _pendingHotkeyTarget = null;
        if (target == null) return;

        if (combo.Equals("Escape", StringComparison.OrdinalIgnoreCase)) return;
        if (combo is "Delete" or "Back")
        {
            target("");
            return;
        }
        target(combo);
    }

    private void RefreshGlobalHotkeyButtons()
    {
        BtnHkStopAll.Content = string.IsNullOrEmpty(_config.HotkeyStopAll) ? "Sem atalho" : _config.HotkeyStopAll;
        BtnHkToggleFx.Content = string.IsNullOrEmpty(_config.HotkeyToggleFx) ? "Sem atalho" : _config.HotkeyToggleFx;
        BtnHkToggleMute.Content = string.IsNullOrEmpty(_config.HotkeyToggleMute) ? "Sem atalho" : _config.HotkeyToggleMute;
        BtnHkToggleHear.Content = string.IsNullOrEmpty(_config.HotkeyToggleHear) ? "Sem atalho" : _config.HotkeyToggleHear;
    }

    // --- UI Polling (VU meters, active sound glow, RAM readout) ---

    private void UiTimer_Tick(object? sender, EventArgs e)
    {
        // Smooth meters (bar width max ~175px)
        const double maxBar = 175.0;
        double inW = Math.Clamp(Math.Sqrt(_audio.InputLevel) * maxBar, 0, maxBar);
        double outW = Math.Clamp(Math.Sqrt(_audio.OutputLevel) * maxBar, 0, maxBar);
        MicVuFill.Width = inW;
        OutVuFill.Width = outW;
        MicVuFill.Background = BrushFromHex(_audio.InputLevel > 0.85f ? "#E7654F" : "#8DBF6A");
        GateLed.Fill = BrushFromHex(_audio.GateOpen ? "#8DBF6A" : "#4A4033");

        // Highlight actively playing sound pads in Banana Gold
        var playing = _audio.GetPlayingSoundIds();
        foreach (var (id, border) in _padCardBorders)
        {
            bool isPlaying = playing.Contains(id);
            if (isPlaying)
            {
                border.BorderBrush = BrushFromHex("#F5C842");
                border.BorderThickness = new Thickness(2.2);
            }
            else if (!border.IsMouseOver)
            {
                border.BorderBrush = BrushFromHex("#332C23");
                border.BorderThickness = new Thickness(1.2);
            }
        }

        if (++_memTickCounter >= 25) // every ~1 second
        {
            _memTickCounter = 0;
            using var proc = Process.GetCurrentProcess();
            long mb = proc.WorkingSet64 / (1024 * 1024);
            MemoryUsageText.Text = _aiVoice.IsRunning
                ? $"RAM: {mb} MB • GPU: {_aiVoice.VramMb} MB"
                : $"RAM: {mb} MB • 48kHz";
            AiInferMsLabel.Text = _aiVoice.IsLiveActive && _aiVoice.LastInferMs > 0
                ? $"Infer: {_aiVoice.LastInferMs:0} ms"
                : (_aiVoice.IsRunning ? "GPU Pronta" : "Infer: -- ms");
        }
    }

    // --- Event Handlers ---

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (PanelSoundboard == null || PanelVoicebox == null || PanelAiVoices == null || PanelSettings == null) return;
        PanelSoundboard.Visibility = NavSoundboard.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelVoicebox.Visibility = NavVoicebox.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelAiVoices.Visibility = NavAiVoices.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelSettings.Visibility = NavSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AddSound_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Adicionar Sons ao Soundboard",
            Filter = "Arquivos de Áudio|*.mp3;*.wav;*.ogg;*.m4a;*.aac;*.wma;*.aiff|Todos os arquivos|*.*",
            Multiselect = true
        };
        if (dlg.ShowDialog() == true)
            ImportFiles(dlg.FileNames);
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            if (NavAiVoices.IsChecked == true)
                ImportAiVoiceFiles(files);
            else
                ImportFiles(files);
        }
    }

    private void ImportFiles(IEnumerable<string> paths)
    {
        int added = 0;
        var errors = new List<string>();
        foreach (string path in paths)
        {
            if (!SupportedExts.Contains(Path.GetExtension(path))) continue;
            try
            {
                var pad = _store.ImportAudioFile(path);
                _config.SoundPads.Add(pad);
                added++;
            }
            catch (Exception ex)
            {
                errors.Add($"{Path.GetFileName(path)}: {ex.Message}");
            }
        }

        if (added > 0)
        {
            SaveConfigSafe();
            RenderSoundPads();
            NavSoundboard.IsChecked = true;
        }
        if (errors.Count > 0)
        {
            MessageBox.Show("Alguns arquivos não puderam ser importados:\n" + string.Join("\n", errors),
                "BananaDesk", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void SearchSoundBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (SearchPlaceholder != null)
            SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchSoundBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        if (!_isInitializing) RenderSoundPads();
    }

    private void OverlapCheck_Click(object sender, RoutedEventArgs e)
    {
        _config.OverlapSounds = OverlapCheck.IsChecked == true;
        SyncAudioFlags();
        SaveConfigSafe();
    }

    private void StopAllSounds_Click(object sender, RoutedEventArgs e) => _audio.StopAllSounds();

    private void CancelCapture_Click(object sender, RoutedEventArgs e)
    {
        _hotkeys.IsCapturing = false;
        _pendingHotkeyTarget = null;
        HotkeyCaptureBanner.Visibility = Visibility.Collapsed;
    }

    private void ResetVoiceLab_Click(object sender, RoutedEventArgs e) => SelectPreset(BuiltInPresets.All[0]);

    private void SaveCustomPreset_Click(object sender, RoutedEventArgs e)
    {
        var dlg = CreateThemedDialog("Salvar Preset de Voz — BananaDesk", 360);
        var sp = new StackPanel { Margin = new Thickness(16) };
        sp.Children.Add(new TextBlock { Text = "Nome da sua voz customizada:", Foreground = BrushFromHex("#B5A893"), Margin = new Thickness(0, 0, 0, 6) });
        var box = new TextBox { Text = "Minha Voz", Margin = new Thickness(0, 0, 0, 12) };
        var btn = new Button { Content = "Salvar Preset", Style = (Style)FindResource("BananaButton") };
        btn.Click += (_, _) => dlg.DialogResult = true;
        sp.Children.Add(box);
        sp.Children.Add(btn);
        dlg.Content = sp;

        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(box.Text))
        {
            var custom = new VoicePreset
            {
                Id = "custom_" + Guid.NewGuid().ToString("N")[..6],
                Name = box.Text.Trim(),
                Emoji = "✨",
                AccentHex = "#5865F2",
                Description = "Preset personalizado do Voice Lab",
                IsBuiltIn = false,
                Params = _config.ActiveParams.Clone()
            };
            _config.CustomPresets.Add(custom);
            _config.ActivePresetId = custom.Id;
            SaveConfigSafe();
            RenderVoicePresets();
            UpdateActivePresetBadge();
        }
    }

    private void DeviceCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        _config.InputDeviceId = (InputDeviceCombo.SelectedItem as AudioDeviceInfo)?.Id;
        _config.VirtualOutputDeviceId = (VirtualOutputCombo.SelectedItem as AudioDeviceInfo)?.Id;
        _config.MonitorOutputDeviceId = (MonitorOutputCombo.SelectedItem as AudioDeviceInfo)?.Id;
        RestartAudioEngine();
    }

    private void RefreshDevices_Click(object sender, RoutedEventArgs e)
    {
        _isInitializing = true;
        PopulateDevicesAndApplyConfig();
        _isInitializing = false;
        RestartAudioEngine();
    }

    private void OpenVbCableSite_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://vb-audio.com/Cable/") { UseShellExecute = true });
        }
        catch { }
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e) =>
        await CheckUpdatesInternalAsync(silent: false);

    private async Task CheckUpdatesInternalAsync(bool silent)
    {
        if (!silent)
        {
            BtnCheckUpdates.IsEnabled = false;
            SettingsUpdateStatus.Text = "Verificando novas versões no GitHub...";
        }
        try
        {
            var info = await AppUpdater.CheckForUpdatesAsync();
            if (info.Available)
            {
                _pendingUpdate = info;
                UpdateBannerTitle.Text = $"🍌 Atualização BananaDesk v{info.LatestVersion} disponível! (você usa v{info.CurrentVersion})";
                UpdateBannerNotes.Text = string.IsNullOrWhiteSpace(info.Notes)
                    ? "Clique em Atualizar Agora para baixar e reiniciar automaticamente."
                    : info.Notes;
                UpdateBanner.Visibility = Visibility.Visible;
                SettingsUpdateStatus.Text = $"Nova versão v{info.LatestVersion} pronta para instalar!";
            }
            else if (!silent)
            {
                SettingsUpdateStatus.Text = $"✅ Você já está na versão mais recente (v{AppUpdater.CurrentVersion}).";
            }
        }
        catch
        {
            if (!silent)
                SettingsUpdateStatus.Text = "Não foi possível verificar atualizações agora (sem conexão ou release ainda não publicada).";
        }
        finally
        {
            if (!silent) BtnCheckUpdates.IsEnabled = true;
        }
    }

    private async void InstallUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdate == null) return;
        BtnInstallUpdate.IsEnabled = false;
        BtnInstallUpdate.Content = "⬇️ Baixando 0%...";

        var (ok, err) = await AppUpdater.DownloadAndApplyUpdateAsync(
            _pendingUpdate,
            startInTray: !IsVisible,
            onProgress: pct => Dispatcher.BeginInvoke(() => BtnInstallUpdate.Content = $"⬇️ Baixando {pct}%..."));

        if (!ok)
        {
            BtnInstallUpdate.IsEnabled = true;
            BtnInstallUpdate.Content = "⬇️ Atualizar Agora";
            MessageBox.Show(err, "BananaDesk Atualização", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        ExitCompletely();
    }

    private void DismissUpdate_Click(object sender, RoutedEventArgs e) =>
        UpdateBanner.Visibility = Visibility.Collapsed;

    private void MinimizeToTrayCheck_Click(object sender, RoutedEventArgs e)
    {
        _config.MinimizeToTray = MinimizeToTrayCheck.IsChecked == true;
        SaveConfigSafe();
    }

    private void NoiseGateCheck_Click(object sender, RoutedEventArgs e)
    {
        _config.NoiseGateEnabled = NoiseGateCheck.IsChecked == true;
        SyncAudioFlags();
        SaveConfigSafe();
    }

    private void NoiseGateSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (NoiseGateDbLabel == null || NoiseGateSlider == null) return;
        _config.NoiseGateThresholdDb = (float)NoiseGateSlider.Value;
        NoiseGateDbLabel.Text = $"{_config.NoiseGateThresholdDb:0} dB";
        if (!_isInitializing)
        {
            SyncAudioFlags();
            SaveConfigSafe();
        }
    }

    private void BindGlobalHotkey_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag) return;
        BeginHotkeyCapture($"ação \"{tag}\"", combo =>
        {
            switch (tag)
            {
                case "StopAll": _config.HotkeyStopAll = combo; break;
                case "ToggleFx": _config.HotkeyToggleFx = combo; break;
                case "ToggleMute": _config.HotkeyToggleMute = combo; break;
                case "ToggleHear": _config.HotkeyToggleHear = combo; break;
            }
            SaveConfigSafe();
            RefreshGlobalHotkeyButtons();
            NavSettings.IsChecked = true;
        });
    }

    private void ToggleFxBtn_Click(object sender, RoutedEventArgs e)
    {
        _config.VoiceChangerEnabled = ToggleFxBtn.IsChecked == true;
        SyncAudioFlags();
        UpdateActivePresetBadge();
        SaveConfigSafe();
    }

    private void ToggleHearBtn_Click(object sender, RoutedEventArgs e)
    {
        _config.HearMyself = ToggleHearBtn.IsChecked == true;
        SyncAudioFlags();
        SaveConfigSafe();
    }

    private void ToggleMuteBtn_Click(object sender, RoutedEventArgs e)
    {
        _config.MicMuted = ToggleMuteBtn.IsChecked == true;
        UpdateMuteToggleStyle();
        SyncAudioFlags();
        SaveConfigSafe();
    }

    private void UpdateMuteToggleStyle()
    {
        ToggleMuteBtn.Content = _config.MicMuted ? "🔇 Mic Mutado" : "🎙️ Mic Ativo";
    }

    private void MixerSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isInitializing || MicVolLabel == null || MicVolSlider == null || SbCableVolSlider == null || SbMonVolSlider == null) return;
        _config.MicVolume = (float)MicVolSlider.Value;
        _config.SoundboardCableVolume = (float)SbCableVolSlider.Value;
        _config.SoundboardMonitorVolume = (float)SbMonVolSlider.Value;
        SyncAudioFlags();
        SaveConfigSafe();
    }

    // --- System Tray & Clean Exit ---

    private void SetupTrayIcon()
    {
        _trayIcon = new WinForms.NotifyIcon
        {
            Text = "BananaDesk — BananaLab",
            Icon = LoadAppIcon(),
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(RestoreFromTray);

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("🍌 Abrir BananaDesk", null, (_, _) => Dispatcher.Invoke(RestoreFromTray));
        menu.Items.Add("⏹ Parar Todos os Sons", null, (_, _) => Dispatcher.Invoke(() => _audio.StopAllSounds()));
        menu.Items.Add("🎭 Alternar Modulador", null, (_, _) => Dispatcher.Invoke(() =>
        {
            ToggleFxBtn.IsChecked = !(ToggleFxBtn.IsChecked == true);
            ToggleFxBtn_Click(this, new RoutedEventArgs());
        }));
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Sair do BananaDesk", null, (_, _) => Dispatcher.Invoke(ExitCompletely));
        _trayIcon.ContextMenuStrip = menu;
    }

    private Window CreateThemedDialog(string title, double width)
    {
        var dlg = new Window
        {
            Title = title,
            Width = width,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            Background = BrushFromHex("#1B1712"),
            Foreground = BrushFromHex("#F4EDE1"),
            ResizeMode = ResizeMode.NoResize,
            Icon = Icon
        };
        dlg.SourceInitialized += (_, _) => ApplyDarkTitlebar(dlg);
        return dlg;
    }

    private void ApplyBananaLabWindowChrome()
    {
        try
        {
            string icoPath = Path.Combine(AppContext.BaseDirectory, "app.ico");
            if (File.Exists(icoPath))
                Icon = BitmapFrame.Create(new Uri(icoPath, UriKind.Absolute));
            ApplyDarkTitlebar(this);
        }
        catch { }
    }

    private static void ApplyDarkTitlebar(Window window)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            int dark = 1;
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));          // DWMWA_USE_IMMERSIVE_DARK_MODE
            int captionColor = 0x0012171B;                                    // #1B1712 (BGR)
            DwmSetWindowAttribute(hwnd, 35, ref captionColor, sizeof(int));   // DWMWA_CAPTION_COLOR
            int textColor = 0x00E1EDF4;                                       // #F4EDE1 (BGR)
            DwmSetWindowAttribute(hwnd, 36, ref textColor, sizeof(int));      // DWMWA_TEXT_COLOR
            int borderColor = 0x00232C33;                                     // #332C23 (BGR)
            DwmSetWindowAttribute(hwnd, 34, ref borderColor, sizeof(int));    // DWMWA_BORDER_COLOR
        }
        catch { }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_reallyClosing && _config.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            if (!_shownTrayTip && _trayIcon != null)
            {
                _shownTrayTip = true;
                _trayIcon.ShowBalloonTip(2500, "BananaDesk rodando em segundo plano",
                    "Seus efeitos e atalhos continuam ativos no Discord. Clique duas vezes no ícone para abrir.",
                    WinForms.ToolTipIcon.Info);
            }
            return;
        }
        CleanupAll();
    }

    private void ExitCompletely()
    {
        _reallyClosing = true;
        CleanupAll();
        Close();
        Application.Current.Shutdown();
    }

    private void CleanupAll()
    {
        _uiTimer.Stop();
        SaveConfigSafe();
        _hotkeys.Dispose();
        _aiVoice.Dispose();
        _audio.Dispose();
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
    }

    // --- Helpers ---

    private static Button MakeTinyIconBtn(string glyph, string tooltip, Action onClick)
    {
        var btn = new Button
        {
            Content = glyph, Width = 22, Height = 22, FontSize = 11,
            Background = Brushes.Transparent, Foreground = BrushFromHex("#A89C8B"),
            BorderThickness = new Thickness(0), Cursor = Cursors.Hand, ToolTip = tooltip
        };
        btn.MouseEnter += (_, _) => btn.Foreground = BrushFromHex("#F5C842");
        btn.MouseLeave += (_, _) => btn.Foreground = BrushFromHex("#A89C8B");
        btn.Click += (_, ev) => { ev.Handled = true; onClick(); };
        return btn;
    }

    private static bool IsInsideInteractiveChild(DependencyObject? src, DependencyObject root)
    {
        while (src != null && src != root)
        {
            if (src is Button or Slider) return true;
            src = VisualTreeHelper.GetParent(src);
        }
        return false;
    }

    private static SolidColorBrush BrushFromHex(string hex) =>
        new((Color)ColorConverter.ConvertFromString(hex));

    private static Drawing.Icon LoadAppIcon()
    {
        try
        {
            string icoPath = Path.Combine(AppContext.BaseDirectory, "app.ico");
            if (File.Exists(icoPath)) return new Drawing.Icon(icoPath);
        }
        catch { }
        return Drawing.SystemIcons.Application;
    }
}

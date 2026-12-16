using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using SysCenter.Models;
using SysCenter.Services;
using IOPath = System.IO.Path;

namespace SysCenter;

public partial class MainWindow : Window
{
    private enum DiskViewMode { Folders, TopFiles, Search }

    private readonly StartupService _startup = new();
    private readonly CleanupService _cleanup = new();
    private readonly SystemMonitorService _monitor = new();
    private readonly ProcessMonitorService _processMonitor = new();
    private readonly DiskAnalyzerService _diskAnalyzer = new();
    private readonly AppScannerService _appScanner = new();
    private readonly TrayIconService _tray = new();
    private readonly HardwareMonitorService _hardwareMonitor;
    private readonly HardwareInfoService _hardwareService;

    private OverlayWindow _overlayWindow;

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };

    private readonly double[] _cpuHist = new double[60];
    private readonly double[] _ramHist = new double[60];
    private readonly double[] _recvHist = new double[60];
    private readonly double[] _sendHist = new double[60];

    private List<CleanupCategory> _lastCleanup = new();
    private List<InstalledApp> _allApps = new();
    private AppSettings _settings = new();
    private bool _suppressSettingsEvents;
    private bool _suppressTraySettings;

    private int _processTick;
    private bool _isScanningProcesses;

    private bool _startupLoaded;
    private bool _isLoadingStartup;
    private bool _drivesLoaded;
    private bool _appsLoaded;
    private bool _hardwareLoaded;
    private bool _isLoadingHardware;
    private HardwareInfo _cachedHardware;
    private bool _monitorHistoryPrefilled;

    private CancellationTokenSource _diskCts;
    private CancellationTokenSource _searchCts;
    private CancellationTokenSource _topFilesCts;
    private bool _isSearching;
    private bool _isLoadingTopFiles;
    private DiskViewMode _diskMode = DiskViewMode.Folders;

    private string _currentDiskPath = "";
    private readonly Stack<string> _diskHistory = new();

    private bool _isExiting;

    private static readonly Brush NetSendBrush =
        Freeze(new SolidColorBrush(Color.FromRgb(0x4C, 0xC3, 0x8A)));

    public MainWindow()
    {
        _suppressSettingsEvents = true;

        _hardwareMonitor = new HardwareMonitorService();
        _hardwareService = new HardwareInfoService(_hardwareMonitor);

        InitializeComponent();

        Loaded += MainWindow_Loaded;
        SourceInitialized += MainWindow_SourceInitialized;
        StateChanged += MainWindow_StateChanged;
        Closing += MainWindow_Closing;
        Closed += MainWindow_Closed;

        _timer.Tick += Timer_Tick;
    }

    private void MainWindow_SourceInitialized(object sender, EventArgs e)
    {
        try { _tray.Attach(this, RestoreFromTray, ExitApplication); }
        catch { }
    }

    private void RestoreFromTray()
    {
        Dispatcher.Invoke(() =>
        {
            if (_isExiting) return;
            Show();
            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;
            Activate();
        });
    }

    private void ExitApplication()
    {
        Dispatcher.Invoke(() =>
        {
            if (_isExiting) return;
            _isExiting = true;

            try { _tray.Dispose(); } catch { }
            try { _overlayWindow?.Close(); } catch { }
            try { _hardwareMonitor.Dispose(); } catch { }

            Application.Current.Shutdown();
        });
    }

    private void MainWindow_Closing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_isExiting && _settings.CloseToTray)
        {
            e.Cancel = true;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_isExiting)
                {
                    try { Hide(); } catch { }
                }
            }));
        }
        else if (!_isExiting)
        {
            _isExiting = true;
            _timer.Stop();
            try { _overlayWindow?.Close(); } catch { }
        }
    }

    private void MainWindow_Closed(object sender, EventArgs e)
    {
        _timer.Stop();
        try { _overlayWindow?.Close(); } catch { }
        try { _tray.Dispose(); } catch { }
        try { _hardwareMonitor.Dispose(); } catch { }
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        _settings = SettingsService.Load();
        ApplySettingsToUi(_settings);
        SettingsService.Apply(_settings);
        UpdateThemeButtonText();

        // Синхронизируем чекбокс автозапуска с фактическим состоянием реестра
        _suppressTraySettings = true;
        try
        {
            if (AutoStartCheck != null)
                AutoStartCheck.IsChecked = _startup.IsSelfAutoStartEnabled();
            if (CloseToTrayCheck != null)
                CloseToTrayCheck.IsChecked = _settings.CloseToTray;
        }
        finally
        {
            _suppressTraySettings = false;
        }

        Dispatcher.BeginInvoke(new Action(() =>
        {
            AnimateNavIndicator(NavStartup, false);
        }), DispatcherPriority.Loaded);

        _timer.Start();
        UpdateOverlayState();

        _ = LoadStartupAsync();
        _ = LoadHardwareInfoAsync();

        // Если запущено с --minimized — скрываем окно без мерцания
        var args = Environment.GetCommandLineArgs();
        if (args != null && args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase)))
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try { Hide(); } catch { }
            }), DispatcherPriority.Send);
        }
    }

    private void MainWindow_StateChanged(object sender, EventArgs e)
    {
        if (FindName("MaxIcon") is System.Windows.Shapes.Path maxIcon &&
            FindName("RestoreIcon") is System.Windows.Shapes.Path restoreIcon)
        {
            bool maximized = WindowState == WindowState.Maximized;
            maxIcon.Visibility = maximized ? Visibility.Collapsed : Visibility.Visible;
            restoreIcon.Visibility = maximized ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void Timer_Tick(object sender, EventArgs e)
    {
        if (NavMonitor.IsChecked != true) return;

        UpdateMonitor();

        _processTick++;
        if (_processTick >= 2)
        {
            _processTick = 0;
            _ = UpdateProcessesAsync();
        }
    }

    private void UpdateOverlayState()
    {
        if (_settings.OverlayEnabled)
        {
            if (_overlayWindow == null)
            {
                _overlayWindow = new OverlayWindow(_hardwareMonitor);
                _overlayWindow.Closed += (_, _) => _overlayWindow = null;
                _overlayWindow.Show();
            }

            _overlayWindow.SetCorner(_settings.OverlayCorner);
        }
        else
        {
            if (_overlayWindow != null)
            {
                try { _overlayWindow.Close(); } catch { }
                _overlayWindow = null;
            }
        }
    }

    private void OverlaySetting_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressSettingsEvents || !IsLoaded) return;
        if (OverlayEnabledCheck == null || OverlayCornerCombo == null) return;

        _settings.OverlayEnabled = OverlayEnabledCheck.IsChecked == true;

        if (OverlayCornerCombo.SelectedItem is ComboBoxItem item &&
            item.Tag is string corner)
        {
            _settings.OverlayCorner = corner;
        }

        SettingsService.Save(_settings);
        UpdateOverlayState();
    }

    private void AutoStartSetting_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressTraySettings || _suppressSettingsEvents || !IsLoaded) return;
        if (AutoStartCheck == null) return;

        bool enabled = AutoStartCheck.IsChecked == true;
        bool ok = enabled ? _startup.EnableSelfAutoStart() : _startup.DisableSelfAutoStart();

        _settings.AutoStart = enabled;
        SettingsService.Save(_settings);

        if (SettingsStatus != null)
            SettingsStatus.Text = ok
                ? (enabled ? "Автозапуск включён" : "Автозапуск выключен")
                : "Не удалось изменить автозапуск";
    }

    private void CloseToTraySetting_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressTraySettings || _suppressSettingsEvents || !IsLoaded) return;
        if (CloseToTrayCheck == null) return;

        _settings.CloseToTray = CloseToTrayCheck.IsChecked == true;
        SettingsService.Save(_settings);

        if (SettingsStatus != null)
            SettingsStatus.Text = _settings.CloseToTray
                ? "Крестик сворачивает в трей"
                : "Крестик закрывает приложение";
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void AnimatePanel(FrameworkElement panel)
    {
        if (panel == null || !IsLoaded) return;

        panel.Opacity = 0;

        var tt = panel.RenderTransform as TranslateTransform;
        if (tt == null)
        {
            tt = new TranslateTransform();
            panel.RenderTransform = tt;
        }
        tt.Y = 10;

        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        var slide = new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

        panel.BeginAnimation(UIElement.OpacityProperty, fade);
        tt.BeginAnimation(TranslateTransform.YProperty, slide, HandoffBehavior.SnapshotAndReplace);
    }

    private void AnimateNavIndicator(RadioButton rb, bool animate)
    {
        if (rb == null || NavIndicator == null || NavStackPanel == null) return;
        if (rb.ActualHeight <= 0)
        {
            Dispatcher.BeginInvoke(new Action(() => AnimateNavIndicator(rb, animate)), DispatcherPriority.Loaded);
            return;
        }

        var pos = rb.TranslatePoint(new Point(0, 0), NavStackPanel);
        NavIndicator.Height = rb.ActualHeight;

        if (NavIndicator.RenderTransform is not TranslateTransform tt)
        {
            tt = new TranslateTransform();
            NavIndicator.RenderTransform = tt;
        }

        if (animate && IsLoaded)
        {
            var anim = new DoubleAnimation(pos.Y, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            tt.BeginAnimation(TranslateTransform.YProperty, anim, HandoffBehavior.SnapshotAndReplace);
        }
        else
        {
            tt.BeginAnimation(TranslateTransform.YProperty, null);
            tt.Y = pos.Y;
        }
    }

    private void PulseButton(UIElement el)
    {
        if (el == null || !IsLoaded) return;

        var anim = new DoubleAnimationUsingKeyFrames();
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(0.65, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(0))));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(180)))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });

        el.BeginAnimation(UIElement.OpacityProperty, anim);
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (StartupPanel == null || CleanupPanel == null || DiskPanel == null ||
            MonitorPanel == null || SystemPanel == null ||
            AppsPanel == null || SettingsPanel == null)
            return;

        var rb = sender as RadioButton;

        StartupPanel.Visibility = NavStartup.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        CleanupPanel.Visibility = NavCleanup.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        DiskPanel.Visibility = NavDisk.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        MonitorPanel.Visibility = NavMonitor.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        SystemPanel.Visibility = NavSystem.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        AppsPanel.Visibility = NavApps.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanel.Visibility = NavSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        FrameworkElement active = null;
        if (NavStartup.IsChecked == true) active = StartupPanel;
        else if (NavCleanup.IsChecked == true) active = CleanupPanel;
        else if (NavDisk.IsChecked == true) active = DiskPanel;
        else if (NavMonitor.IsChecked == true) active = MonitorPanel;
        else if (NavSystem.IsChecked == true) active = SystemPanel;
        else if (NavApps.IsChecked == true) active = AppsPanel;
        else if (NavSettings.IsChecked == true) active = SettingsPanel;

        if (active != null) AnimatePanel(active);

        if (rb != null)
        {
            AnimateNavIndicator(rb, true);
            PulseButton(rb);
        }

        if (NavStartup.IsChecked == true)
        {
            if (!_startupLoaded && !_isLoadingStartup)
                _ = LoadStartupAsync();
        }
        else if (NavDisk.IsChecked == true)
        {
            if (!_drivesLoaded)
            {
                _drivesLoaded = true;
                LoadDrives();
            }
        }
        else if (NavMonitor.IsChecked == true)
        {
            if (!_monitorHistoryPrefilled)
            {
                _monitorHistoryPrefilled = true;
                var initial = _monitor.Sample();
                for (int i = 0; i < _cpuHist.Length; i++)
                {
                    _cpuHist[i] = initial.CpuPercent;
                    _ramHist[i] = initial.RamPercent;
                    _recvHist[i] = initial.NetRecvKbps;
                    _sendHist[i] = initial.NetSendKbps;
                }
            }

            UpdateMonitor();
            DrawAllGraphs();
        }
        else if (NavSystem.IsChecked == true)
        {
            if (_cachedHardware != null) ApplyHardwareInfo(_cachedHardware);
            if (!_hardwareLoaded && !_isLoadingHardware)
                _ = LoadHardwareInfoAsync();
        }
        else if (NavApps.IsChecked == true)
        {
            if (!_appsLoaded) _ = RefreshAppsAsync();
        }
    }

    private void ThemeBtn_Click(object sender, RoutedEventArgs e)
    {
        var target = SettingsService.IsDarkBackground(_settings) ? "Светлая" : "Тёмная классика";
        ApplyPreset(target);
    }

    private void Preset_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is string name) ApplyPreset(name);
    }

    private void ApplyPreset(string name)
    {
        var preset = AppSettings.CreatePreset(name);

        preset.OverlayEnabled = _settings.OverlayEnabled;
        preset.OverlayCorner = _settings.OverlayCorner;
        preset.AutoStart = _settings.AutoStart;
        preset.CloseToTray = _settings.CloseToTray;

        _settings = preset;
        ApplySettingsToUi(preset);
        SettingsService.Apply(preset);
        SettingsService.Save(preset);
        UpdateThemeButtonText();
        UpdateOverlayState();

        if (NavMonitor.IsChecked == true) DrawAllGraphs();
        if (SettingsStatus != null)
            SettingsStatus.Text = $"Применён пресет: {name}";
    }

    private void ApplySettingsToUi(AppSettings s)
    {
        if (BgStartBox == null || BgEndBox == null ||
            AccentBox == null || CardBox == null ||
            AngleSlider == null || OpacitySlider == null ||
            AngleValue == null || OpacityValue == null ||
            SettingsStatus == null)
            return;

        _suppressSettingsEvents = true;

        BgStartBox.Text = SettingsService.TryNormalizeHex(s.BgStart, out var bs) ? bs : s.BgStart;
        BgEndBox.Text = SettingsService.TryNormalizeHex(s.BgEnd, out var be) ? be : s.BgEnd;
        AccentBox.Text = SettingsService.TryNormalizeHex(s.Accent, out var ac) ? ac : s.Accent;
        CardBox.Text = SettingsService.TryNormalizeHex(s.Card, out var cd) ? cd : s.Card;

        AngleSlider.Value = Math.Clamp(s.Angle, 0, 360);
        OpacitySlider.Value = Math.Clamp(s.CardOpacity, 0.3, 1.0);

        AngleValue.Text = $"{AngleSlider.Value:F0}°";
        OpacityValue.Text = $"{OpacitySlider.Value:F2}";

        if (OverlayEnabledCheck != null)
            OverlayEnabledCheck.IsChecked = s.OverlayEnabled;

        if (OverlayCornerCombo != null)
        {
            string corner = string.IsNullOrWhiteSpace(s.OverlayCorner) ? "TopRight" : s.OverlayCorner;
            foreach (var obj in OverlayCornerCombo.Items)
            {
                if (obj is ComboBoxItem item && item.Tag is string tag &&
                    string.Equals(tag, corner, StringComparison.OrdinalIgnoreCase))
                {
                    OverlayCornerCombo.SelectedItem = item;
                    break;
                }
            }
        }

        if (AutoStartCheck != null) AutoStartCheck.IsChecked = s.AutoStart;
        if (CloseToTrayCheck != null) CloseToTrayCheck.IsChecked = s.CloseToTray;

        _suppressSettingsEvents = false;
    }

    private void SettingsInput_Changed(object sender, TextChangedEventArgs e)
    {
        if (_suppressSettingsEvents || !IsLoaded) return;
        ApplySettingsFromUi();
    }

    private void SettingsSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressSettingsEvents || !IsLoaded) return;
        ApplySettingsFromUi();
    }

    private void ApplySettingsFromUi()
    {
        if (!IsLoaded) return;
        if (BgStartBox == null || BgEndBox == null ||
            AccentBox == null || CardBox == null ||
            AngleSlider == null || OpacitySlider == null ||
            AngleValue == null || OpacityValue == null ||
            SettingsStatus == null)
            return;

        if (!SettingsService.TryNormalizeHex(BgStartBox.Text, out var bgStart) ||
            !SettingsService.TryNormalizeHex(BgEndBox.Text, out var bgEnd) ||
            !SettingsService.TryNormalizeHex(AccentBox.Text, out var accent) ||
            !SettingsService.TryNormalizeHex(CardBox.Text, out var card))
        {
            SettingsStatus.Text = "Некорректный Hex-цвет. Формат: #RRGGBB";
            return;
        }

        _settings.BgStart = bgStart;
        _settings.BgEnd = bgEnd;
        _settings.Accent = accent;
        _settings.Card = card;
        _settings.Angle = AngleSlider.Value;
        _settings.CardOpacity = OpacitySlider.Value;

        AngleValue.Text = $"{_settings.Angle:F0}°";
        OpacityValue.Text = $"{_settings.CardOpacity:F2}";

        SettingsService.Apply(_settings);
        SettingsService.Save(_settings);
        UpdateThemeButtonText();
        if (NavMonitor.IsChecked == true) DrawAllGraphs();

        SettingsStatus.Text = "Применено и сохранено";
    }

    private void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        ApplySettingsFromUi();
        SettingsService.Save(_settings);
        if (SettingsStatus != null) SettingsStatus.Text = "Настройки сохранены";
    }

    private void ResetSettings_Click(object sender, RoutedEventArgs e)
    {
        ApplyPreset("Тёмная классика");
        if (SettingsStatus != null) SettingsStatus.Text = "Настройки сброшены";
    }

    private void ExportSettings_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = "Экспорт настроек",
            Filter = "JSON (*.json)|*.json",
            FileName = "syscenter-settings.json"
        };

        if (dlg.ShowDialog(this) != true) return;

        try
        {
            var json = JsonSerializer.Serialize(_settings, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(dlg.FileName, json);
            if (SettingsStatus != null) SettingsStatus.Text = "Настройки экспортированы";
        }
        catch (Exception ex) { MessageBox.Show("Ошибка экспорта: " + ex.Message, "SysCenter"); }
    }

    private void ImportSettings_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Импорт настроек",
            Filter = "JSON (*.json)|*.json"
        };

        if (dlg.ShowDialog(this) != true) return;

        try
        {
            var json = File.ReadAllText(dlg.FileName);
            var loaded = JsonSerializer.Deserialize<AppSettings>(json);
            if (loaded == null) throw new InvalidOperationException("Пустой или некорректный JSON");

            if (!SettingsService.TryNormalizeHex(loaded.BgStart, out _) ||
                !SettingsService.TryNormalizeHex(loaded.BgEnd, out _) ||
                !SettingsService.TryNormalizeHex(loaded.Accent, out _) ||
                !SettingsService.TryNormalizeHex(loaded.Card, out _))
                throw new InvalidOperationException("Некорректный Hex-цвет в файле настроек");

            loaded.Angle = Math.Clamp(loaded.Angle, 0, 360);
            loaded.CardOpacity = Math.Clamp(loaded.CardOpacity, 0.3, 1.0);

            _settings = loaded;
            ApplySettingsToUi(_settings);
            SettingsService.Apply(_settings);
            SettingsService.Save(_settings);
            UpdateThemeButtonText();
            UpdateOverlayState();

            if (NavMonitor.IsChecked == true) DrawAllGraphs();

            if (SettingsStatus != null) SettingsStatus.Text = "Настройки импортированы";
        }
        catch (Exception ex) { MessageBox.Show("Ошибка импорта: " + ex.Message, "SysCenter"); }
    }

    private void UpdateThemeButtonText()
    {
        if (ThemeBtn != null)
            ThemeBtn.Content = SettingsService.IsDarkBackground(_settings) ? "Тёмная тема" : "Светлая тема";
    }

    private static Brush Freeze(SolidColorBrush b) { b.Freeze(); return b; }

    // ---------------- Автозагрузка ----------------

    private async Task LoadStartupAsync()
    {
        if (_isLoadingStartup) return;
        _isLoadingStartup = true;

        try
        {
            var list = await Task.Run(() => _startup.GetAll());
            StartupList.ItemsSource = list;
            _startupLoaded = true;
        }
        catch (Exception ex) { MessageBox.Show("Ошибка чтения автозагрузки: " + ex.Message, "SysCenter"); }
        finally { _isLoadingStartup = false; }
    }

    private async void RefreshStartup_Click(object sender, RoutedEventArgs e)
    {
        _startupLoaded = false;
        await LoadStartupAsync();
    }

    private void ToggleStartup_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.DataContext is not StartupItem item) return;
        try
        {
            if (item.IsEnabled) _startup.Disable(item);
            else _startup.Enable(item);
            _ = LoadStartupAsync();
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "SysCenter"); }
    }

    // ---------------- Очистка ----------------

    private async void ScanCleanup_Click(object sender, RoutedEventArgs e) => await ScanCleanupAsync();

    private async Task ScanCleanupAsync()
    {
        ScanBtn.IsEnabled = false;
        CleanupSummary.Text = "Сканирование...";

        try
        {
            var cats = await Task.Run(() => _cleanup.Scan());
            _lastCleanup = cats;
            CleanupList.ItemsSource = cats;

            long total = cats.Where(c => c.SizeBytes > 0).Sum(c => c.SizeBytes);
            int cnt = cats.Sum(c => c.FileCount);

            CleanupSummary.Text = $"Всего: {SizeFormat.Format(total)} • {cnt} файлов";
        }
        catch (Exception ex) { CleanupSummary.Text = "Ошибка: " + ex.Message; }
        finally { ScanBtn.IsEnabled = true; }
    }

    private async void CleanCleanup_Click(object sender, RoutedEventArgs e)
    {
        if (_lastCleanup.Count == 0)
        {
            MessageBox.Show("Сначала просканируйте.", "SysCenter");
            return;
        }

        var answer = MessageBox.Show(
            "Очистить выбранные категории? Файлы будут удалены безвозвратно.",
            "Подтверждение", MessageBoxButton.YesNo, MessageBoxImage.Warning);

        if (answer != MessageBoxResult.Yes) return;

        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            var res = await Task.Run(() => _cleanup.Clean(_lastCleanup, hwnd));

            MessageBox.Show(
                $"Освобождено: {SizeFormat.Format(res.FreedBytes)}\n" +
                $"Удалено: {res.Deleted}\n" +
                $"Пропущено: {res.Skipped}", "Очистка");

            await ScanCleanupAsync();
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "SysCenter"); }
    }

    private async void CleanCategory_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.DataContext is not CleanupCategory cat) return;

        var answer = MessageBox.Show(
            $"Очистить «{cat.Name}»? Файлы будут удалены безвозвратно.",
            "Подтверждение", MessageBoxButton.YesNo, MessageBoxImage.Warning);

        if (answer != MessageBoxResult.Yes) return;

        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            var res = await Task.Run(() => _cleanup.CleanCategory(cat, hwnd));

            MessageBox.Show(
                $"«{cat.Name}»\nОсвобождено: {SizeFormat.Format(res.FreedBytes)}\n" +
                $"Удалено: {res.Deleted}\nПропущено: {res.Skipped}", "Очистка");

            await ScanCleanupAsync();
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "SysCenter"); }
    }

    // ---------------- Диск ----------------

    private void LoadDrives()
    {
        try
        {
            var drives = DriveInfo.GetDrives()
                .Where(d => d.IsReady)
                .Select(d => d.RootDirectory.FullName)
                .ToList();

            DiskDriveCombo.ItemsSource = drives;
            if (drives.Count > 0) DiskDriveCombo.SelectedIndex = 0;
        }
        catch { }
    }

    private void UpdateDiskBackButton()
    {
        if (DiskBackBtn != null)
            DiskBackBtn.IsEnabled = _diskHistory.Count > 0;
    }

    private void SetDiskMode(DiskViewMode mode)
    {
        _diskMode = mode;

        if (DiskScroll != null)
            DiskScroll.Visibility = mode == DiskViewMode.Folders ? Visibility.Visible : Visibility.Collapsed;
        if (TopFilesScroll != null)
            TopFilesScroll.Visibility = mode == DiskViewMode.TopFiles ? Visibility.Visible : Visibility.Collapsed;
        if (SearchFilesScroll != null)
            SearchFilesScroll.Visibility = mode == DiskViewMode.Search ? Visibility.Visible : Visibility.Collapsed;
    }

    private void NavigateToDiskPath(string newPath, bool addToHistory = true, bool forceRescan = false)
    {
        if (string.IsNullOrWhiteSpace(newPath)) return;

        if (addToHistory && !string.IsNullOrWhiteSpace(_currentDiskPath) &&
            !string.Equals(_currentDiskPath, newPath, StringComparison.OrdinalIgnoreCase))
            _diskHistory.Push(_currentDiskPath);

        _currentDiskPath = newPath;
        UpdateDiskBackButton();
        SetDiskMode(DiskViewMode.Folders);
        _ = ScanDiskAsync(_currentDiskPath, forceRescan);
    }

    private void DiskDrive_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DiskDriveCombo?.SelectedItem is string root && IsLoaded)
            NavigateToDiskPath(root, true, false);
    }

    private void PickFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Выберите папку для анализа",
            InitialDirectory = string.IsNullOrEmpty(_currentDiskPath) ? "C:\\" : _currentDiskPath
        };

        if (dlg.ShowDialog(this) != true) return;
        NavigateToDiskPath(dlg.FolderName, true, false);
    }

    private void ScanDisk_Click(object sender, RoutedEventArgs e)
    {
        var path = !string.IsNullOrWhiteSpace(_currentDiskPath)
            ? _currentDiskPath
            : DiskDriveCombo?.SelectedItem as string;

        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            MessageBox.Show("Выберите диск или существующую папку.", "SysCenter");
            return;
        }

        SetDiskMode(DiskViewMode.Folders);
        NavigateToDiskPath(path, false, forceRescan: true);
    }

    private void CancelDiskScan_Click(object sender, RoutedEventArgs e)
    {
        try { _diskCts?.Cancel(); } catch { }
    }

    private void DiskBack_Click(object sender, RoutedEventArgs e)
    {
        while (_diskHistory.Count > 0)
        {
            var prev = _diskHistory.Pop();
            if (!string.IsNullOrWhiteSpace(prev) && Directory.Exists(prev))
            {
                _currentDiskPath = prev;
                UpdateDiskBackButton();
                SetDiskMode(DiskViewMode.Folders);
                _ = ScanDiskAsync(_currentDiskPath, false);
                return;
            }
        }

        UpdateDiskBackButton();
    }

    private void DiskUp_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_currentDiskPath)) return;

        try
        {
            var full = IOPath.GetFullPath(_currentDiskPath).TrimEnd('\\');
            var root = IOPath.GetPathRoot(full)?.TrimEnd('\\');

            if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase)) return;

            var parent = Directory.GetParent(full);
            if (parent == null || !parent.Exists) return;

            NavigateToDiskPath(parent.FullName, true, false);
        }
        catch { }
    }

    private void DiskItem_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not FolderSizeItem item) return;
        if (string.IsNullOrWhiteSpace(item.Path) || !Directory.Exists(item.Path)) return;
        if (item.Name == "(файлы в корне)") return;

        NavigateToDiskPath(item.Path, true, false);
    }

    private void ShowFolders_Click(object sender, RoutedEventArgs e)
    {
        SetDiskMode(DiskViewMode.Folders);
    }

    private async void ShowTopFiles_Click(object sender, RoutedEventArgs e)
    {
        if (_isLoadingTopFiles) return;

        var path = !string.IsNullOrWhiteSpace(_currentDiskPath)
            ? _currentDiskPath
            : DiskDriveCombo?.SelectedItem as string;

        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            MessageBox.Show("Выберите диск или существующую папку.", "SysCenter");
            return;
        }

        SetDiskMode(DiskViewMode.TopFiles);
        _isLoadingTopFiles = true;

        try { _topFilesCts?.Cancel(); } catch { }
        _topFilesCts = new CancellationTokenSource();
        var ct = _topFilesCts.Token;

        if (DiskPathText != null)
            DiskPathText.Text = "Топ файлов: сканирование...";

        var progress = new Progress<string>(msg =>
        {
            if (DiskPathText != null) DiskPathText.Text = msg;
        });

        try
        {
            var list = await _diskAnalyzer.GetTopFilesAsync(path, 50, ct, progress);
            if (ct.IsCancellationRequested) return;

            TopFilesList.ItemsSource = list;
            if (DiskPathText != null)
                DiskPathText.Text = $"{path}  •  топ файлов: {list.Count}";
        }
        catch (OperationCanceledException)
        {
            if (DiskPathText != null) DiskPathText.Text = "Сканирование отменено";
        }
        catch (Exception ex)
        {
            if (DiskPathText != null) DiskPathText.Text = "Ошибка: " + ex.Message;
        }
        finally
        {
            _isLoadingTopFiles = false;
        }
    }

    private void DiskSearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            _ = RunDiskSearchAsync();
    }

    private void SearchFiles_Click(object sender, RoutedEventArgs e)
    {
        _ = RunDiskSearchAsync();
    }

    private async Task RunDiskSearchAsync()
    {
        if (_isSearching) return;
        if (DiskSearchBox == null) return;

        string query = (DiskSearchBox.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(query))
        {
            SetDiskMode(DiskViewMode.Folders);
            return;
        }

        var path = !string.IsNullOrWhiteSpace(_currentDiskPath)
            ? _currentDiskPath
            : DiskDriveCombo?.SelectedItem as string;

        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            MessageBox.Show("Выберите диск или существующую папку.", "SysCenter");
            return;
        }

        SetDiskMode(DiskViewMode.Search);
        _isSearching = true;

        try { _searchCts?.Cancel(); } catch { }
        _searchCts = new CancellationTokenSource();
        var ct = _searchCts.Token;

        if (DiskPathText != null)
            DiskPathText.Text = $"Поиск: '{query}'...";

        var progress = new Progress<string>(msg =>
        {
            if (DiskPathText != null) DiskPathText.Text = msg;
        });

        try
        {
            var list = await _diskAnalyzer.SearchFilesAsync(path, query, 300, ct, progress);
            if (ct.IsCancellationRequested) return;

            SearchFilesList.ItemsSource = list;
            if (DiskPathText != null)
                DiskPathText.Text = $"{path}  •  поиск '{query}': найдено {list.Count}";
        }
        catch (OperationCanceledException)
        {
            if (DiskPathText != null) DiskPathText.Text = "Поиск отменён";
        }
        catch (Exception ex)
        {
            if (DiskPathText != null) DiskPathText.Text = "Ошибка поиска: " + ex.Message;
        }
        finally
        {
            _isSearching = false;
        }
    }

    private void OpenFileLocation_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.DataContext is not MftFileEntry entry) return;
        if (string.IsNullOrWhiteSpace(entry.FullPath)) return;

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{entry.FullPath}\"")
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show("Не удалось открыть папку:\n" + ex.Message, "SysCenter");
        }
    }

    private async Task ScanDiskAsync(string path, bool forceRescan = false)
    {
        if (DiskList == null || DiskPathText == null || ScanDiskBtn == null ||
            CancelDiskBtn == null || DiskProgress == null)
            return;

        try { _diskCts?.Cancel(); } catch { }
        _diskCts = new CancellationTokenSource();
        var ct = _diskCts.Token;

        DiskPathText.Text = "Сканирование: " + path;
        ScanDiskBtn.IsEnabled = false;
        CancelDiskBtn.IsEnabled = true;
        DiskProgress.Visibility = Visibility.Visible;
        DiskProgress.IsIndeterminate = true;
        DiskList.ItemsSource = null;

        var progress = new Progress<string>(msg =>
        {
            if (DiskPathText != null) DiskPathText.Text = msg;
        });

        try
        {
            var items = await Task.Run(() => _diskAnalyzer.Scan(path, ct, progress, forceRescan), ct);
            if (ct.IsCancellationRequested) return;

            DiskList.ItemsSource = items;
            long total = items.Sum(x => x.SizeBytes);
            string mode = _diskAnalyzer.LastScanMode;
            DiskPathText.Text = $"{path}  •  всего: {SizeFormat.Format(total)}  •  {mode}";
        }
        catch (OperationCanceledException) { DiskPathText.Text = "Сканирование отменено"; }
        catch (Exception ex) { DiskPathText.Text = "Ошибка: " + ex.Message; }
        finally
        {
            DiskProgress.Visibility = Visibility.Collapsed;
            DiskProgress.IsIndeterminate = false;
            ScanDiskBtn.IsEnabled = true;
            CancelDiskBtn.IsEnabled = false;
        }
    }

    // ---------------- Система ----------------

    private async void RefreshSystem_Click(object sender, RoutedEventArgs e) => await LoadHardwareInfoAsync();

    private async Task LoadHardwareInfoAsync()
    {
        if (_isLoadingHardware) return;
        _isLoadingHardware = true;

        try
        {
            if (RefreshSystemBtn != null) RefreshSystemBtn.IsEnabled = false;
            if (SystemStatusText != null && NavSystem.IsChecked == true)
                SystemStatusText.Text = "Загрузка информации...";

            var info = await _hardwareService.LoadAsync();
            _cachedHardware = info;
            _hardwareLoaded = true;

            if (NavSystem.IsChecked == true)
                ApplyHardwareInfo(info);
        }
        catch (Exception ex)
        {
            if (SystemStatusText != null && NavSystem.IsChecked == true)
                SystemStatusText.Text = "Ошибка: " + ex.Message;
        }
        finally
        {
            if (RefreshSystemBtn != null) RefreshSystemBtn.IsEnabled = true;
            _isLoadingHardware = false;
        }
    }

    private void ApplyHardwareInfo(HardwareInfo info)
    {
        if (info == null) return;

        if (CpuNameText != null) CpuNameText.Text = info.CpuName;
        if (CpuDetailsText != null) CpuDetailsText.Text = $"Потоков: {info.CpuThreads}";
        ApplyTempBadge(CpuTempBadge, CpuTempText, info.CpuTempC, info.CpuTempSource);

        if (GpuNameText != null) GpuNameText.Text = info.GpuName;
        if (GpuDetailsText != null)
        {
            GpuDetailsText.Text = string.IsNullOrWhiteSpace(info.GpuTempSource)
                ? ""
                : $"Источник датчика: {info.GpuTempSource}";
        }
        ApplyTempBadge(GpuTempBadge, GpuTempText, info.GpuTempC, info.GpuTempSource);

        if (MotherboardText != null) MotherboardText.Text = info.Motherboard;
        if (OsText != null)
            OsText.Text = string.IsNullOrWhiteSpace(info.OsVersion)
                ? info.OsName
                : $"{info.OsName} {info.OsVersion}";
        if (RamText != null) RamText.Text = $"{info.RamTotalGb:F1} ГБ";

        if (SystemStatusText != null) SystemStatusText.Text = "Информация обновлена";
    }

    private static void ApplyTempBadge(Border badge, TextBlock text, double? tempC, string source)
    {
        if (badge == null || text == null) return;

        if (!tempC.HasValue)
        {
            badge.Background = new SolidColorBrush(Color.FromArgb(40, 0x8B, 0x93, 0xA1));
            text.Foreground = new SolidColorBrush(Color.FromRgb(0x8B, 0x93, 0xA1));
            text.Text = "н/д";
            badge.ToolTip = "Температура недоступна на этом устройстве";
            return;
        }

        double t = tempC.Value;
        Color bg, fg;

        if (t < 65) { bg = Color.FromArgb(45, 0x4C, 0xC3, 0x8A); fg = Color.FromRgb(0x4C, 0xC3, 0x8A); }
        else if (t <= 80) { bg = Color.FromArgb(45, 0xF5, 0x9E, 0x0B); fg = Color.FromRgb(0xF5, 0x9E, 0x0B); }
        else { bg = Color.FromArgb(45, 0xEF, 0x44, 0x44); fg = Color.FromRgb(0xEF, 0x44, 0x44); }

        var b = new SolidColorBrush(bg); b.Freeze();
        var f = new SolidColorBrush(fg); f.Freeze();

        badge.Background = b;
        text.Foreground = f;
        text.Text = $"{t:F0} °C";
        badge.ToolTip = string.IsNullOrWhiteSpace(source) ? $"{t:F1} °C" : $"{t:F1} °C ({source})";
    }

    // ---------------- Приложения ----------------

    private async void RefreshApps_Click(object sender, RoutedEventArgs e) => await RefreshAppsAsync();

    private async Task RefreshAppsAsync()
    {
        if (RefreshAppsBtn != null) RefreshAppsBtn.IsEnabled = false;
        if (AppsSummary != null) AppsSummary.Text = "Сканирование...";

        try
        {
            var apps = await _appScanner.ScanAsync();
            _allApps = apps;
            _appsLoaded = true;
            ApplyAppsFilter();
        }
        catch (Exception ex) { MessageBox.Show("Ошибка сканирования приложений: " + ex.Message, "SysCenter"); }
        finally { if (RefreshAppsBtn != null) RefreshAppsBtn.IsEnabled = true; }
    }

    private void AppsFilter_Changed(object sender, RoutedEventArgs e) => ApplyAppsFilter();
    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyAppsFilter();

    private void ApplyAppsFilter()
    {
        if (AppsList == null || OnlyGamesCheck == null || SearchBox == null || AppsSummary == null)
            return;

        bool onlyGames = OnlyGamesCheck.IsChecked == true;
        string q = (SearchBox.Text ?? "").Trim();

        var filtered = _allApps.Where(a =>
            (!onlyGames || a.IsGame) &&
            (string.IsNullOrEmpty(q) ||
             a.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
             (a.Publisher ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0))
            .ToList();

        AppsList.ItemsSource = filtered;
        AppsSummary.Text = $"{filtered.Count} из {_allApps.Count}";
    }

    private static string NormalizeUninstallCommand(string cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd)) return cmd;
        if (cmd.IndexOf("msiexec", StringComparison.OrdinalIgnoreCase) < 0) return cmd;

        int idx = cmd.IndexOf("msiexec", StringComparison.OrdinalIgnoreCase);
        var tail = cmd.Substring(idx);

        var match = Regex.Match(tail, @"/[iI](?=\s|\{|\"")");
        if (!match.Success) return cmd;

        var fixedTail = tail.Remove(match.Index, 2).Insert(match.Index, "/X");
        return cmd.Substring(0, idx) + fixedTail;
    }

    private static string ExtractExePath(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var s = command.Trim();
        if (s.StartsWith("\""))
        {
            int end = s.IndexOf('"', 1);
            return end > 1 ? s.Substring(1, end - 1) : s.Trim('"');
        }
        int space = s.IndexOf(' ');
        return space > 0 ? s.Substring(0, space) : s;
    }

    private static bool TryBuildSilentCommand(InstalledApp app, out string fileName, out string arguments)
    {
        fileName = "";
        arguments = "";

        var raw = !string.IsNullOrWhiteSpace(app.QuietUninstallString)
            ? app.QuietUninstallString
            : app.UninstallString;

        if (string.IsNullOrWhiteSpace(raw)) return false;

        if (raw.IndexOf("msiexec", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            var fixedCmd = NormalizeUninstallCommand(raw);
            int idx = fixedCmd.IndexOf("msiexec", StringComparison.OrdinalIgnoreCase);
            var tail = fixedCmd.Substring(idx + "msiexec".Length).Trim();

            if (tail.IndexOf("/qn", StringComparison.OrdinalIgnoreCase) < 0 &&
                tail.IndexOf("/quiet", StringComparison.OrdinalIgnoreCase) < 0)
                tail += " /qn";

            fileName = "msiexec.exe";
            arguments = tail;
            return true;
        }

        var exePath = ExtractExePath(raw);
        if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath)) return false;

        fileName = exePath;
        var exeName = IOPath.GetFileName(exePath).ToLowerInvariant();

        if (exeName.StartsWith("unins") && exeName.EndsWith(".exe"))
        {
            arguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-";
            return true;
        }

        if (exeName == "uninstall.exe" || exeName == "uninst.exe")
        {
            arguments = "/S";
            return true;
        }

        arguments = "";
        return true;
    }

    private static bool RunProcessSilent(string fileName, string arguments, int timeoutMs)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            using var p = Process.Start(psi);
            if (p == null) return false;

            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(); } catch { }
                return false;
            }

            return true;
        }
        catch { return false; }
    }

    private static void KillProcessesInFolder(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return;

        var full = IOPath.GetFullPath(folder).TrimEnd('\\').ToLowerInvariant();

        foreach (var p in Process.GetProcesses())
        {
            try
            {
                var fileName = p.MainModule?.FileName;
                if (string.IsNullOrEmpty(fileName)) continue;

                var fullExe = IOPath.GetFullPath(fileName).ToLowerInvariant();
                if (fullExe.StartsWith(full))
                {
                    p.Kill();
                    p.WaitForExit(1000);
                }
            }
            catch { }
            finally { try { p.Dispose(); } catch { } }
        }
    }

    private static void DeleteRegistryKey(string keyPath)
    {
        try
        {
            var parts = keyPath.Split(new[] { '\\' }, 2);
            if (parts.Length < 2) return;

            RegistryKey root = parts[0].Equals("HKLM", StringComparison.OrdinalIgnoreCase)
                ? Registry.LocalMachine
                : Registry.CurrentUser;

            root.DeleteSubKeyTree(parts[1], false);
        }
        catch { }
    }

    private async Task FastDeleteAppAsync(InstalledApp app)
    {
        await Task.Run(() =>
        {
            if (!string.IsNullOrWhiteSpace(app.InstallLocation))
                KillProcessesInFolder(app.InstallLocation);

            if (TryBuildSilentCommand(app, out var fileName, out var arguments))
                RunProcessSilent(fileName, arguments, 30000);

            if (!string.IsNullOrWhiteSpace(app.InstallLocation))
                KillProcessesInFolder(app.InstallLocation);

            if (!string.IsNullOrWhiteSpace(app.InstallLocation) &&
                Directory.Exists(app.InstallLocation) &&
                IsSafeToDeleteFolder(app.InstallLocation))
                SafeDeleteDir(app.InstallLocation);

            if (!string.IsNullOrWhiteSpace(app.RegistryKeyPath))
                DeleteRegistryKey(app.RegistryKeyPath);
        });
    }

    private async void UninstallApp_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.DataContext is not InstalledApp app) return;

        var confirm = MessageBox.Show(
            $"Быстро удалить «{app.Name}»?\n\n" +
            "Будут остановлены процессы, удалена папка установки и запись реестра.\n" +
            "Действие необратимо.",
            "Быстрое удаление", MessageBoxButton.YesNo, MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        try
        {
            await FastDeleteAppAsync(app);
            MessageBox.Show($"«{app.Name}» удалён.", "SysCenter");
            await RefreshAppsAsync();
        }
        catch (Exception ex) { MessageBox.Show("Ошибка удаления: " + ex.Message, "SysCenter"); }
    }

    private static bool IsSafeToDeleteFolder(string folder)
    {
        try
        {
            var full = IOPath.GetFullPath(folder).TrimEnd('\\');
            if (string.IsNullOrWhiteSpace(full)) return false;

            var root = IOPath.GetPathRoot(full)?.TrimEnd('\\');
            if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase)) return false;

            var parts = full.Split(IOPath.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3) return false;

            var protectedPaths = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
            };

            foreach (var p in protectedPaths)
            {
                if (string.IsNullOrWhiteSpace(p)) continue;
                var prot = IOPath.GetFullPath(p).TrimEnd('\\');
                if (string.Equals(full, prot, StringComparison.OrdinalIgnoreCase) ||
                    prot.StartsWith(full + "\\", StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            return true;
        }
        catch { return false; }
    }

    private static void SafeDeleteDir(string dir)
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    File.SetAttributes(f, FileAttributes.Normal);
                    File.Delete(f);
                }
                catch { }
            }
        }
        catch { }

        try
        {
            foreach (var d in Directory.EnumerateDirectories(dir))
            {
                try
                {
                    var di = new DirectoryInfo(d);
                    if ((di.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    SafeDeleteDir(d);
                }
                catch { }
            }
        }
        catch { }

        try { Directory.Delete(dir, true); } catch { }
    }

    // ---------------- Монитор / Процессы ----------------

    private async Task UpdateProcessesAsync()
    {
        if (_isScanningProcesses) return;
        _isScanningProcesses = true;

        try
        {
            var list = await Task.Run(() => _processMonitor.GetTopProcesses(10));
            if (ProcessList != null) ProcessList.ItemsSource = list;
        }
        catch { }
        finally { _isScanningProcesses = false; }
    }

    private async void KillProcess_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.DataContext is not ProcessInfoItem item) return;

        if (!item.CanKill)
        {
            MessageBox.Show("Этот процесс защищён и не может быть завершён.", "SysCenter");
            return;
        }

        var confirm = MessageBox.Show(
            $"Завершить процесс «{item.ProcessName}» (PID {item.Pid})?",
            "Подтверждение", MessageBoxButton.YesNo, MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        try
        {
            var p = Process.GetProcessById(item.Pid);
            p.Kill();
            p.WaitForExit(1500);
        }
        catch (Exception ex) { MessageBox.Show("Не удалось завершить процесс:\n" + ex.Message, "SysCenter"); }

        await UpdateProcessesAsync();
    }

    private void UpdateMonitor()
    {
        var s = _monitor.Sample();

        Shift(_cpuHist, s.CpuPercent);
        Shift(_ramHist, s.RamPercent);
        Shift(_recvHist, s.NetRecvKbps);
        Shift(_sendHist, s.NetSendKbps);

        if (CpuValue != null) CpuValue.Text = $"{s.CpuPercent:F0}%";
        if (RamValue != null) RamValue.Text = $"{s.RamUsedGb:F1}/{s.RamTotalGb:F0} ГБ";
        if (DiskValue != null) DiskValue.Text = $"{s.DiskFreeGb:F1} ГБ";
        if (NetValue != null) NetValue.Text = $"{s.NetRecvKbps:F0}/{s.NetSendKbps:F0} КБ/с";
        if (PingValue != null)
            PingValue.Text = s.PingMs >= 0 ? $"Ping: {s.PingMs:F0} мс" : "Ping: нет ответа";

        DrawAllGraphs();
    }

    private static void Shift(double[] arr, double value)
    {
        Array.Copy(arr, 1, arr, 0, arr.Length - 1);
        arr[^1] = value;
    }

    private void Graph_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (NavMonitor.IsChecked == true) DrawAllGraphs();
    }

    private void DrawAllGraphs()
    {
        if (CpuCanvas == null || RamCanvas == null || NetCanvas == null) return;

        var accent = Application.Current.Resources["AccentBrush"] as Brush ?? Brushes.DodgerBlue;

        DrawSparkline(CpuCanvas, (accent, _cpuHist, 100.0));
        DrawSparkline(RamCanvas, (accent, _ramHist, 100.0));

        double maxNet = 100;
        for (int i = 0; i < _recvHist.Length; i++)
        {
            if (_recvHist[i] > maxNet) maxNet = _recvHist[i];
            if (_sendHist[i] > maxNet) maxNet = _sendHist[i];
        }
        maxNet *= 1.15;

        DrawSparkline(NetCanvas, (accent, _recvHist, maxNet), (NetSendBrush, _sendHist, maxNet));
    }

    private static void DrawSparkline(Canvas canvas, params (Brush brush, double[] data, double max)[] lines)
    {
        double w = canvas.ActualWidth;
        double h = canvas.ActualHeight;
        if (w < 2 || h < 2) return;

        canvas.Children.Clear();

        foreach (var line in lines)
        {
            var pts = new PointCollection(line.data.Length);
            for (int i = 0; i < line.data.Length; i++)
            {
                double x = i * w / (line.data.Length - 1);
                double norm = Math.Clamp(line.data[i] / line.max, 0, 1);
                double y = h - norm * h;
                pts.Add(new Point(x, y));
            }

            canvas.Children.Add(new Polyline
            {
                Stroke = line.brush,
                StrokeThickness = 1.5,
                StrokeLineJoin = PenLineJoin.Round,
                Points = pts
            });
        }
    }
}
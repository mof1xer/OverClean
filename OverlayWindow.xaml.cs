using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using SysCenter.Services;

namespace SysCenter;

public partial class OverlayWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;

    private const uint MONITOR_DEFAULTTONEAREST = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    private static IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex) =>
        IntPtr.Size == 8
            ? GetWindowLongPtr64(hWnd, nIndex)
            : new IntPtr(GetWindowLong32(hWnd, nIndex));

    private static IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong) =>
        IntPtr.Size == 8
            ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong)
            : new IntPtr(SetWindowLong32(hWnd, nIndex, dwNewLong.ToInt32()));

    private readonly HardwareMonitorService _monitor;
    private readonly DispatcherTimer _sampleTimer;
    private readonly DispatcherTimer _topmostTimer;

    private IntPtr _hwnd;
    private string _corner = "TopRight";
    private bool _isUpdating;
    private bool _positioned;
    private bool _isPositioning;
    private bool _isClosed;

    public OverlayWindow(HardwareMonitorService monitor)
    {
        _monitor = monitor;

        InitializeComponent();

        SourceInitialized += OverlayWindow_SourceInitialized;
        Loaded += OverlayWindow_Loaded;
        Closed += OverlayWindow_Closed;
        SizeChanged += OverlayWindow_SizeChanged;

        _sampleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _sampleTimer.Tick += async (_, _) => await UpdateSampleAsync();

        _topmostTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _topmostTimer.Tick += (_, _) => ReassertTopmost();
    }

    private void OverlayWindow_SourceInitialized(object sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        if (_hwnd == IntPtr.Zero) return;

        var ex = GetWindowLongPtr(_hwnd, GWL_EXSTYLE).ToInt64();
        ex |= WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_LAYERED;
        SetWindowLongPtr(_hwnd, GWL_EXSTYLE, new IntPtr(ex));
    }

    private void OverlayWindow_Loaded(object sender, RoutedEventArgs e)
    {
        SetCorner(_corner);
        _sampleTimer.Start();
        _topmostTimer.Start();
        _ = UpdateSampleAsync();
    }

    private void OverlayWindow_Closed(object sender, EventArgs e)
    {
        _isClosed = true;
        _sampleTimer.Stop();
        _topmostTimer.Stop();
    }

    private void OverlayWindow_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_positioned && !_isPositioning)
            SetCorner(_corner);
    }

    public void SetCorner(string corner)
    {
        if (_isClosed || _isPositioning) return;
        if (string.IsNullOrWhiteSpace(corner)) corner = "TopRight";
        _corner = corner;

        _isPositioning = true;
        try
        {
            UpdateLayout();

            if (_hwnd == IntPtr.Zero)
                _hwnd = new WindowInteropHelper(this).Handle;

            if (_hwnd == IntPtr.Zero) return;

            double dipW = ActualWidth > 0 ? ActualWidth : 200;
            double dipH = ActualHeight > 0 ? ActualHeight : 66;

            uint dpi = 96;
            try { dpi = GetDpiForWindow(_hwnd); } catch { }
            if (dpi == 0) dpi = 96;
            double scale = dpi / 96.0;

            int widthPx = (int)Math.Ceiling(dipW * scale);
            int heightPx = (int)Math.Ceiling(dipH * scale);
            int marginPx = (int)Math.Ceiling(14 * scale);

            RECT work = GetWorkAreaPixels(_hwnd);

            int x, y;
            switch (corner)
            {
                case "TopLeft":
                    x = work.Left + marginPx;
                    y = work.Top + marginPx;
                    break;
                case "BottomRight":
                    x = work.Right - widthPx - marginPx;
                    y = work.Bottom - heightPx - marginPx;
                    break;
                case "BottomLeft":
                    x = work.Left + marginPx;
                    y = work.Bottom - heightPx - marginPx;
                    break;
                default:
                    x = work.Right - widthPx - marginPx;
                    y = work.Top + marginPx;
                    break;
            }

            if (x < work.Left) x = work.Left;
            if (y < work.Top) y = work.Top;
            if (x + widthPx > work.Right) x = work.Right - widthPx;
            if (y + heightPx > work.Bottom) y = work.Bottom - heightPx;

            SetWindowPos(_hwnd, HWND_TOPMOST, x, y, widthPx, heightPx,
                SWP_NOACTIVATE | SWP_SHOWWINDOW);

            _positioned = true;
        }
        catch { }
        finally
        {
            _isPositioning = false;
        }
    }

    private static RECT GetWorkAreaPixels(IntPtr hwnd)
    {
        try
        {
            IntPtr hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            if (hMon != IntPtr.Zero)
            {
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfo(hMon, ref mi))
                    return mi.rcWork;
            }
        }
        catch { }

        double scale = 1.0;
        try { scale = GetDpiForWindow(hwnd) / 96.0; if (scale <= 0) scale = 1.0; } catch { }

        var wa = SystemParameters.WorkArea;
        return new RECT
        {
            Left = (int)(wa.Left * scale),
            Top = (int)(wa.Top * scale),
            Right = (int)(wa.Right * scale),
            Bottom = (int)(wa.Bottom * scale)
        };
    }

    private void ReassertTopmost()
    {
        if (_isClosed || _hwnd == IntPtr.Zero) return;

        try
        {
            SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
        }
        catch { }
    }

    private async Task UpdateSampleAsync()
    {
        if (_isClosed || _isUpdating) return;
        _isUpdating = true;

        try
        {
            var m = await Task.Run(() => _monitor.Sample());
            if (!_isClosed)
                ApplyMetrics(m);
        }
        catch { }
        finally
        {
            _isUpdating = false;
        }
    }

    private void ApplyMetrics(OverlayMetrics m)
    {
        if (m == null) return;

        if (m.GpuTempC.HasValue && IsFinite(m.GpuTempC.Value))
        {
            double t = Math.Clamp(m.GpuTempC.Value, 0, 150);
            GpuTempText.Text = $"{t:F0}°C";
            GpuTempText.Foreground = TempBrush(t);
        }
        else
        {
            GpuTempText.Text = "н/д";
            GpuTempText.Foreground = MutedBrush();
        }

        if (m.GpuLoadPercent.HasValue && IsFinite(m.GpuLoadPercent.Value))
        {
            double gpuLoad = Math.Clamp(m.GpuLoadPercent.Value, 0, 100);
            GpuLoadBar.Value = gpuLoad;
            GpuLoadText.Text = $"{gpuLoad:F0}%";
        }
        else
        {
            GpuLoadBar.Value = 0;
            GpuLoadText.Text = "—";
        }

        if (m.CpuTempC.HasValue && IsFinite(m.CpuTempC.Value))
        {
            double t = Math.Clamp(m.CpuTempC.Value, 0, 150);
            CpuTempText.Text = $"{t:F0}°C";
            CpuTempText.Foreground = TempBrush(t);
        }
        else
        {
            CpuTempText.Text = "н/д";
            CpuTempText.Foreground = MutedBrush();
        }

        double cpuLoad = IsFinite(m.CpuLoadPercent)
            ? Math.Clamp(m.CpuLoadPercent, 0, 100)
            : 0;
        CpuLoadBar.Value = cpuLoad;
        CpuLoadText.Text = $"{cpuLoad:F0}%";
    }

    private static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);

    private static Brush MutedBrush()
    {
        var b = new SolidColorBrush(Color.FromRgb(0x8B, 0x93, 0xA1));
        b.Freeze();
        return b;
    }

    private static Brush TempBrush(double tempC)
    {
        Color c;
        if (tempC < 65)
            c = Color.FromRgb(0x4C, 0xC3, 0x8A);
        else if (tempC <= 80)
            c = Color.FromRgb(0xF5, 0x9E, 0x0B);
        else
            c = Color.FromRgb(0xEF, 0x44, 0x44);

        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
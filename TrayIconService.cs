using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace SysCenter.Services;

public class TrayIconService : IDisposable
{
    private const int WmUser = 0x0400;
    private const int WmTrayIcon = WmUser + 101;
    private const int WmLButtonDblClk = 0x0203;
    private const int WmRButtonUp = 0x0205;

    private const uint NimAdd = 0x00000000;
    private const uint NimDelete = 0x00000002;

    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;

    private const uint IdiApplication = 32512;

    private IntPtr _hwnd;
    private HwndSource _source;
    private IntPtr _iconHandle;
    private bool _ownsIcon;
    private bool _added;
    private uint _taskbarCreatedMsg;
    private Action _onOpen;
    private Action _onExit;
    private Window _ownerWindow;
    private Window _menuWindow;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(string lpszFile, int nIconIndex,
        out IntPtr phiconLarge, out IntPtr phiconSmall, uint nIcons);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    public void Attach(Window window, Action onOpen, Action onExit)
    {
        _ownerWindow = window;
        _onOpen = onOpen;
        _onExit = onExit;

        _hwnd = new WindowInteropHelper(window).Handle;
        if (_hwnd == IntPtr.Zero) return;

        _source = HwndSource.FromHwnd(_hwnd);
        _source?.AddHook(WndProc);

        _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");

        LoadIconHandle();
        AddIcon();
    }

    private void LoadIconHandle()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
            {
                if (ExtractIconExW(exe, 0, out var large, out _, 1) > 0 && large != IntPtr.Zero)
                {
                    _iconHandle = large;
                    _ownsIcon = true;
                    return;
                }
            }
        }
        catch { }

        try
        {
            _iconHandle = LoadIconW(IntPtr.Zero, (IntPtr)IdiApplication);
            _ownsIcon = false;
        }
        catch
        {
            _iconHandle = IntPtr.Zero;
        }
    }

    private void AddIcon()
    {
        if (_hwnd == IntPtr.Zero) return;

        var nid = new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = 1,
            uFlags = NifMessage | NifIcon | NifTip,
            uCallbackMessage = WmTrayIcon,
            hIcon = _iconHandle,
            szTip = "SysCenter"
        };

        _added = Shell_NotifyIconW(NimAdd, ref nid);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmTrayIcon)
        {
            int mouseMsg = lParam.ToInt32() & 0xFFFF;

            if (mouseMsg == WmLButtonDblClk)
            {
                _onOpen?.Invoke();
                handled = true;
            }
            else if (mouseMsg == WmRButtonUp)
            {
                ShowTrayMenu();
                handled = true;
            }
        }
        else if (_taskbarCreatedMsg != 0 && msg == _taskbarCreatedMsg)
        {
            _added = false;
            AddIcon();
        }

        return IntPtr.Zero;
    }

    private void CloseMenuSafely(Window menuWindow, ref bool isClosing)
    {
        if (isClosing) return;
        isClosing = true;

        try { menuWindow.Close(); } catch { }
        if (ReferenceEquals(_menuWindow, menuWindow))
            _menuWindow = null;
    }

    private void ShowTrayMenu()
    {
        if (_ownerWindow == null) return;

        // Если меню уже открыто — не создаём второе
        if (_menuWindow != null)
        {
            try
            {
                if (_menuWindow.IsVisible)
                    _menuWindow.Activate();
                return;
            }
            catch
            {
                _menuWindow = null;
            }
        }

        var res = Application.Current?.Resources;
        var cardBrush = res?["CardBrush"] as Brush ?? Brushes.Black;
        var borderBrush = res?["CardBorderBrush"] as Brush ?? Brushes.Gray;
        var textBrush = res?["TextBrush"] as Brush ?? Brushes.White;

        var menuWindow = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            SizeToContent = SizeToContent.WidthAndHeight,
            ShowInTaskbar = false,
            Topmost = true,
            ResizeMode = ResizeMode.NoResize,
            ShowActivated = true
        };

        _menuWindow = menuWindow;
        bool isClosing = false;

        var border = new Border
        {
            Background = cardBrush,
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(4)
        };

        var panel = new StackPanel();

        var openBtn = CreateMenuButton("Открыть", textBrush);
        openBtn.Click += (_, _) =>
        {
            CloseMenuSafely(menuWindow, ref isClosing);
            _onOpen?.Invoke();
        };

        var exitBtn = CreateMenuButton("Выход", textBrush);
        exitBtn.Click += (_, _) =>
        {
            CloseMenuSafely(menuWindow, ref isClosing);
            _onExit?.Invoke();
        };

        panel.Children.Add(openBtn);
        panel.Children.Add(exitBtn);
        border.Child = panel;
        menuWindow.Content = border;

        try
        {
            GetCursorPos(out var pt);
            var dpi = VisualTreeHelper.GetDpi(_ownerWindow);

            double left = pt.X / dpi.DpiScaleX;
            double top = pt.Y / dpi.DpiScaleY - 64;

            var work = SystemParameters.WorkArea;
            if (left + 140 > work.Right) left = work.Right - 140;
            if (left < work.Left) left = work.Left;
            if (top + 64 > work.Bottom) top = work.Bottom - 64;
            if (top < work.Top) top = work.Top;

            menuWindow.WindowStartupLocation = WindowStartupLocation.Manual;
            menuWindow.Left = left;
            menuWindow.Top = top;
        }
        catch
        {
            menuWindow.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        menuWindow.Deactivated += (_, _) => CloseMenuSafely(menuWindow, ref isClosing);
        menuWindow.Closed += (_, _) =>
        {
            if (ReferenceEquals(_menuWindow, menuWindow))
                _menuWindow = null;
        };

        menuWindow.Show();
        menuWindow.Activate();
    }

    private static Button CreateMenuButton(string text, Brush foreground)
    {
        return new Button
        {
            Content = text,
            Foreground = foreground,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(14, 6, 14, 6),
            HorizontalContentAlignment = HorizontalAlignment.Left,
            FontSize = 12,
            Cursor = System.Windows.Input.Cursors.Hand
        };
    }

    public void Dispose()
    {
        try
        {
            if (_added && _hwnd != IntPtr.Zero)
            {
                var nid = new NOTIFYICONDATA
                {
                    cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
                    hWnd = _hwnd,
                    uID = 1
                };
                Shell_NotifyIconW(NimDelete, ref nid);
            }
        }
        catch { }

        try { _source?.RemoveHook(WndProc); } catch { }

        if (_ownsIcon && _iconHandle != IntPtr.Zero)
        {
            try { DestroyIcon(_iconHandle); } catch { }
        }

        _iconHandle = IntPtr.Zero;
        _source = null;
        _hwnd = IntPtr.Zero;
    }
}
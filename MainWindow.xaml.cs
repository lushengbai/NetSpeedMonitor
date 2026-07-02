using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace NetSpeedMonitor;

public partial class MainWindow : Window
{
    private const string AllInterfaces = "__ALL__";
    private const int HistoryLen = 60;

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Queue<double> _downHist = new();
    private readonly Queue<double> _upHist = new();

    private long _lastRx;
    private long _lastTx;
    private DateTime _lastTick;
    private string _selectedInterface = AllInterfaces;
    private bool _locked;
    private bool _useBits;
    private bool _showChart = true;
    private bool _hasSavedPosition;

    // 网卡列表缓存：仅在网络变化或兜底周期到达时重建，避免每秒枚举整个网络栈
    private NetworkInterface[] _cachedNics = Array.Empty<NetworkInterface>();
    private volatile bool _nicCacheDirty = true;
    private int _ticksSinceNicRefresh;
    private const int NicRefreshTicks = 30; // 兜底：至少每 30 秒重建一次，兜住漏掉的变更事件

    private System.Windows.Forms.NotifyIcon? _tray;
    private IntPtr _lastIconHandle = IntPtr.Zero;
    private System.Drawing.Icon? _lastIcon;

    // 托盘绘制资源：不可变，进程内复用，避免每秒重建 GDI 对象
    private static readonly System.Drawing.Font TrayFont =
        new("Segoe UI", 5.5f, System.Drawing.FontStyle.Regular, System.Drawing.GraphicsUnit.Point);
    private static readonly System.Drawing.SolidBrush TrayDownBrush =
        new(System.Drawing.Color.FromArgb(0x6F, 0xD0, 0xFF));
    private static readonly System.Drawing.SolidBrush TrayUpBrush =
        new(System.Drawing.Color.FromArgb(0xFF, 0xA0, 0x7A));

    // 托盘上次绘制的短文本，相同则跳过整次重绘
    private string _lastDownShort = "";
    private string _lastUpShort = "";

    private static readonly string ConfigDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NetSpeedMonitor");
    private static readonly string ConfigPath = Path.Combine(ConfigDir, "settings.ini");

    private const string RunRegPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppRegName = "NetSpeedMonitor";

    public MainWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Closing += OnClosing;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        LoadConfig();
        PositionIfNeeded();

        InterfaceMenu.SubmenuOpened += (_, _) => BuildInterfaceMenu();
        BuildInterfaceMenu();
        StartupItem.IsChecked = IsStartupEnabled();
        LockItem.IsChecked = _locked;
        BitsItem.IsChecked = _useBits;
        ChartItem.IsChecked = _showChart;
        ApplyChartVisibility();

        InitTray();

        // 网络地址/可用性变化时标记缓存失效，下一 tick 重建网卡列表
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;

        (_lastRx, _lastTx) = ReadCounters();
        _lastTick = DateTime.Now;

        _timer.Tick += OnTick;
        _timer.Start();
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _timer.Stop();
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        SaveConfig();
        if (_tray != null)
        {
            _tray.Visible = false;
            _tray.Dispose();
            _tray = null;
        }
        if (_lastIconHandle != IntPtr.Zero)
        {
            _lastIcon?.Dispose();
            _lastIcon = null;
            DestroyIcon(_lastIconHandle);
            _lastIconHandle = IntPtr.Zero;
        }
    }

    // ---------- 采样与显示 ----------

    private void OnTick(object? sender, EventArgs e)
    {
        var (rx, tx) = ReadCounters();
        var now = DateTime.Now;
        double seconds = (now - _lastTick).TotalSeconds;
        if (seconds <= 0.001) seconds = 1;

        double down = Math.Max(0, rx - _lastRx) / seconds;
        double up = Math.Max(0, tx - _lastTx) / seconds;

        DownText.Text = Format(down);
        UpText.Text = Format(up);

        if (_showChart)
        {
            PushHistory(down, up);
            UpdateChart();
        }
        UpdateTrayIcon(down, up);

        _lastRx = rx;
        _lastTx = tx;
        _lastTick = now;
    }

    /// <summary>累计读取所选网卡（或全部活动网卡）的收发字节数。</summary>
    private (long rx, long tx) ReadCounters()
    {
        // 网络变化或兜底周期到达时才重建网卡列表；平时复用缓存实例读实时计数
        if (_nicCacheDirty || _ticksSinceNicRefresh++ >= NicRefreshTicks)
            RefreshNicCache();

        long rx = 0, tx = 0;
        foreach (var ni in _cachedNics)
        {
            if (_selectedInterface != AllInterfaces && ni.Id != _selectedInterface) continue;
            try
            {
                var s = ni.GetIPStatistics();
                rx += s.BytesReceived;
                tx += s.BytesSent;
            }
            catch
            {
                // 某些虚拟适配器不支持统计，跳过
            }
        }
        return (rx, tx);
    }

    /// <summary>重建活动网卡快照（排除回环与隧道）。缓存实例上的 GetIPStatistics() 仍返回实时数据。</summary>
    private void RefreshNicCache()
    {
        try
        {
            _cachedNics = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up
                            && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                            && n.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                .ToArray();
        }
        catch
        {
            _cachedNics = Array.Empty<NetworkInterface>();
        }
        _nicCacheDirty = false;
        _ticksSinceNicRefresh = 0;
    }

    // 事件在线程池线程触发；仅置 volatile 标志，实际重建延到 UI 线程的下一 tick
    private void OnNetworkAddressChanged(object? sender, EventArgs e) => _nicCacheDirty = true;
    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e) => _nicCacheDirty = true;

    // ---------- 单位换算 ----------

    /// <summary>主显示：字节 (B/s·KB/s·MB/s) 或比特 (bps·Kbps·Mbps) 之间切换。</summary>
    private string Format(double bytesPerSec)
    {
        if (_useBits)
        {
            double bits = bytesPerSec * 8.0;
            if (bits < 1000) return $"{bits:0} bps";
            if (bits < 1000d * 1000) return $"{bits / 1000d:0.0} Kbps";
            if (bits < 1000d * 1000 * 1000) return $"{bits / (1000d * 1000):0.00} Mbps";
            return $"{bits / (1000d * 1000 * 1000):0.00} Gbps";
        }
        if (bytesPerSec < 1024) return $"{bytesPerSec:0} B/s";
        if (bytesPerSec < 1024d * 1024) return $"{bytesPerSec / 1024d:0.0} KB/s";
        if (bytesPerSec < 1024d * 1024 * 1024) return $"{bytesPerSec / (1024d * 1024):0.00} MB/s";
        return $"{bytesPerSec / (1024d * 1024 * 1024):0.00} GB/s";
    }

    /// <summary>托盘图标用的极简格式（无 /s，最多 3 字符 + 单位）。</summary>
    private static string FormatShort(double bytesPerSec, bool bits)
    {
        double v = bits ? bytesPerSec * 8.0 : bytesPerSec;
        double k = bits ? 1000d : 1024d;
        string[] units = { "", "K", "M", "G" };
        int i = 0;
        while (v >= k && i < units.Length - 1) { v /= k; i++; }
        if (i == 0) return $"{v:0}";
        return v < 10 ? $"{v:0.0}{units[i]}" : $"{v:0}{units[i]}";
    }

    // ---------- 实时曲线图 ----------

    private void PushHistory(double down, double up)
    {
        _downHist.Enqueue(down);
        _upHist.Enqueue(up);
        while (_downHist.Count > HistoryLen) _downHist.Dequeue();
        while (_upHist.Count > HistoryLen) _upHist.Dequeue();
    }

    private void ChartCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateChart();

    private void UpdateChart()
    {
        double w = ChartCanvas.ActualWidth;
        double h = ChartCanvas.ActualHeight;
        if (w <= 0 || h <= 0) return;

        double max = 1;
        foreach (var d in _downHist) if (d > max) max = d;
        foreach (var u in _upHist) if (u > max) max = u;

        DownLine.Points = BuildPoints(_downHist, w, h, max);
        UpLine.Points = BuildPoints(_upHist, w, h, max);
    }

    private static PointCollection BuildPoints(Queue<double> hist, double w, double h, double max)
    {
        var pts = new PointCollection();
        int n = hist.Count;
        if (n == 0) return pts;

        const double pad = 2;
        double stepX = n > 1 ? w / (n - 1) : w;
        int i = 0;
        foreach (var v in hist)
        {
            double x = i * stepX;
            double y = h - pad - (v / max) * (h - 2 * pad);
            pts.Add(new Point(x, y));
            i++;
        }
        return pts;
    }

    // ---------- 交互 ----------

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_locked && e.ButtonState == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { /* 拖动过程中偶发的无效操作 */ }
        }
    }

    private void BuildInterfaceMenu()
    {
        InterfaceMenu.Items.Clear();

        var all = new MenuItem
        {
            Header = "全部（合计）",
            IsCheckable = true,
            IsChecked = _selectedInterface == AllInterfaces,
            Tag = AllInterfaces
        };
        all.Click += InterfaceItem_Click;
        InterfaceMenu.Items.Add(all);
        InterfaceMenu.Items.Add(new Separator());

        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces()
                     .Where(n => n.OperationalStatus == OperationalStatus.Up
                                 && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                                 && n.NetworkInterfaceType != NetworkInterfaceType.Tunnel))
        {
            var item = new MenuItem
            {
                Header = ni.Name,
                IsCheckable = true,
                IsChecked = ni.Id == _selectedInterface,
                Tag = ni.Id
            };
            item.Click += InterfaceItem_Click;
            InterfaceMenu.Items.Add(item);
        }
    }

    private void InterfaceItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string id }) return;
        _selectedInterface = id;
        foreach (var obj in InterfaceMenu.Items)
            if (obj is MenuItem m)
                m.IsChecked = (m.Tag as string) == id;

        // 切换网卡后重置基线与历史，避免瞬时尖峰
        (_lastRx, _lastTx) = ReadCounters();
        _lastTick = DateTime.Now;
        _downHist.Clear();
        _upHist.Clear();
        SaveConfig();
    }

    private void LockItem_Click(object sender, RoutedEventArgs e)
    {
        _locked = LockItem.IsChecked;
        SaveConfig();
    }

    private void BitsItem_Click(object sender, RoutedEventArgs e)
    {
        _useBits = BitsItem.IsChecked;
        SaveConfig();
    }

    private void ChartItem_Click(object sender, RoutedEventArgs e)
    {
        _showChart = ChartItem.IsChecked;
        if (_showChart)
        {
            // 关闭期间未采样，重开时清空旧数据，曲线从当前时刻重新填充
            _downHist.Clear();
            _upHist.Clear();
            DownLine.Points = new PointCollection();
            UpLine.Points = new PointCollection();
        }
        ApplyChartVisibility();
        SaveConfig();
    }

    private void ApplyChartVisibility()
    {
        ChartBox.Visibility = _showChart ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ExitItem_Click(object sender, RoutedEventArgs e) => Close();

    // ---------- 托盘图标 ----------

    private void InitTray()
    {
        _tray = new System.Windows.Forms.NotifyIcon
        {
            Text = "网速监测",
            Icon = System.Drawing.SystemIcons.Application,
            Visible = true
        };

        var menu = new System.Windows.Forms.ContextMenuStrip();
        var showItem = new System.Windows.Forms.ToolStripMenuItem("显示 / 隐藏窗口");
        showItem.Click += (_, _) => ToggleWindow();
        var exitItem = new System.Windows.Forms.ToolStripMenuItem("退出");
        exitItem.Click += (_, _) => Close();
        menu.Items.Add(showItem);
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add(exitItem);

        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => ToggleWindow();
    }

    private void ToggleWindow()
    {
        if (IsVisible)
        {
            Hide();
        }
        else
        {
            Show();
            Topmost = true;
            Activate();
        }
    }

    /// <summary>把当前上/下行速度实时绘制到 16x16 托盘图标上（两行）。</summary>
    private void UpdateTrayIcon(double down, double up)
    {
        if (_tray == null) return;

        // 托盘用粗粒度短文本；数字未变化则无需重绘（空闲时绝大多数 tick 走这里）
        string ds = FormatShort(down, _useBits);
        string us = FormatShort(up, _useBits);
        if (ds == _lastDownShort && us == _lastUpShort) return;

        try
        {
            using var bmp = new System.Drawing.Bitmap(16, 16);
            using (var g = System.Drawing.Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
                g.Clear(System.Drawing.Color.Transparent);
                g.DrawString(ds, TrayFont, TrayDownBrush, -2f, -2f);
                g.DrawString(us, TrayFont, TrayUpBrush, -2f, 6f);
            }

            IntPtr hIcon = bmp.GetHicon();
            var newIcon = System.Drawing.Icon.FromHandle(hIcon);
            _tray.Icon = newIcon;

            // 释放上一帧：先托管包装、再原生句柄
            _lastIcon?.Dispose();
            if (_lastIconHandle != IntPtr.Zero) DestroyIcon(_lastIconHandle);
            _lastIcon = newIcon;
            _lastIconHandle = hIcon;

            _lastDownShort = ds;
            _lastUpShort = us;
        }
        catch
        {
            // 图标绘制失败不影响主功能
        }
    }

    // ---------- 开机自启动（写入当前用户 Run 键） ----------

    private static bool IsStartupEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegPath, false);
            return key?.GetValue(AppRegName) != null;
        }
        catch { return false; }
    }

    private void StartupItem_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegPath, true)
                            ?? Registry.CurrentUser.CreateSubKey(RunRegPath);
            var exe = Environment.ProcessPath;
            if (StartupItem.IsChecked && !string.IsNullOrEmpty(exe))
                key!.SetValue(AppRegName, $"\"{exe}\"");
            else
                key!.DeleteValue(AppRegName, false);
        }
        catch (Exception ex)
        {
            MessageBox.Show("设置开机自启动失败：" + ex.Message, "网速监测",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            StartupItem.IsChecked = IsStartupEnabled();
        }
    }

    // ---------- 配置持久化 ----------

    private void LoadConfig()
    {
        try
        {
            if (!File.Exists(ConfigPath)) return;
            foreach (var line in File.ReadAllLines(ConfigPath))
            {
                var idx = line.IndexOf('=');
                if (idx <= 0) continue;
                var key = line[..idx].Trim();
                var val = line[(idx + 1)..].Trim();
                switch (key)
                {
                    case "Left":
                        if (double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out var l))
                        { Left = l; _hasSavedPosition = true; }
                        break;
                    case "Top":
                        if (double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out var t))
                        { Top = t; _hasSavedPosition = true; }
                        break;
                    case "Interface":
                        if (!string.IsNullOrWhiteSpace(val)) _selectedInterface = val;
                        break;
                    case "Locked":
                        _locked = val == "1";
                        break;
                    case "Bits":
                        _useBits = val == "1";
                        break;
                    case "Chart":
                        _showChart = val == "1";
                        break;
                }
            }
        }
        catch { /* 配置损坏时用默认值 */ }
    }

    private void SaveConfig()
    {
        try
        {
            Directory.CreateDirectory(ConfigDir);
            File.WriteAllLines(ConfigPath, new[]
            {
                $"Left={Left.ToString(CultureInfo.InvariantCulture)}",
                $"Top={Top.ToString(CultureInfo.InvariantCulture)}",
                $"Interface={_selectedInterface}",
                $"Locked={(_locked ? "1" : "0")}",
                $"Bits={(_useBits ? "1" : "0")}",
                $"Chart={(_showChart ? "1" : "0")}",
            });
        }
        catch { /* 忽略写入失败 */ }
    }

    private void PositionIfNeeded()
    {
        var area = SystemParameters.WorkArea;
        double w = ActualWidth > 0 ? ActualWidth : Width;
        double h = ActualHeight > 0 ? ActualHeight : 96;

        if (!_hasSavedPosition)
        {
            Left = area.Right - w - 12;
            Top = area.Top + 12;
            return;
        }

        var vLeft = SystemParameters.VirtualScreenLeft;
        var vTop = SystemParameters.VirtualScreenTop;
        var vRight = vLeft + SystemParameters.VirtualScreenWidth;
        var vBottom = vTop + SystemParameters.VirtualScreenHeight;
        if (Left < vLeft || Top < vTop || Left + w > vRight || Top + h > vBottom)
        {
            Left = area.Right - w - 12;
            Top = area.Top + 12;
        }
    }

    // ---------- 工具窗口（隐藏 Alt+Tab 图标） ----------

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
            SetWindowLong(hwnd, GWL_EXSTYLE, ex | WS_EX_TOOLWINDOW);
        }
        catch { /* P/Invoke 失败不影响主功能 */ }
    }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr handle);
}

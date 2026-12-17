using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WinForms = System.Windows.Forms;

namespace WinTool;

/// <summary>滚动截屏入口：借用当前选区启动一次滚动会话，结束时返回拼接好的长图。</summary>
internal static class ScrollCapture
{
    static ScrollSession? s_current;

    public static bool Active => s_current != null;

    public static async Task<BitmapSource?> CaptureAsync(Int32Rect area)
    {
        if (s_current != null) return null;
        var session = new ScrollSession(area);
        s_current = session;
        try
        {
            session.Start();
            return await session.Completion;
        }
        finally
        {
            if (s_current == session) s_current = null;
        }
    }
}

/// <summary>
/// 一次滚动截屏会话（参考 Stackshot 的 ScrollSession）：
/// 抓取线程按固定频率截图并交给 ScrollStitcher 拼接；UI 线程轮询 Esc/Enter、驱动自动滚动和更新 HUD/预览。
/// </summary>
internal sealed class ScrollSession
{
    const int Interval = 120;        // 抓图间隔 ms
    const int WheelGap = 70;         // 自动滚动：一帧稳定后再滚下一步的间隔
    const int WheelTimeout = 1500;   // 自动滚动：等稳定帧超时
    const int AutoEndMs = 3200;      // 自动滚动：停止增长这么久就结束
    const long MaxPixels = 40_000_000;
    const int ConfirmAgainMs = 2500;

    readonly Int32Rect area;
    readonly ScrollStitcher stitcher;
    readonly Stopwatch clock = new();
    readonly DispatcherTimer ui = new() { Interval = TimeSpan.FromMilliseconds(40) };
    readonly TaskCompletionSource<BitmapSource?> tcs = new();
    readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    readonly List<ScrollMaskOverlay> masks = new();
    readonly double scale;
    readonly IntPtr target;

    ScrollHudWindow? hud;
    ScrollPreviewWindow? preview;
    int previewFor = -1;
    long previewAt;
    Thread? worker;

    volatile bool stopping, cancelled, auto;
    volatile int lost, lastAdded;
    long lastGrowth, doneT0 = -1, upAt = -1;
    long doneArmed = -1;
    bool escDown = true, enterDown = true, ended, waiting;
    double nextWheel;
    long wheelAt;
    int idle, wheelDelta = -120;
    Native.POINT autoAt, cursorWas;
    bool hasCursorWas;

    public ScrollSession(Int32Rect area)
    {
        this.area = area;
        var center = new Native.POINT { X = area.X + area.Width / 2, Y = area.Y + area.Height / 2 };
        // 在遮罩出现之前记下选区下面的目标窗口，用于判断 Esc/Enter 是否发给目标程序（而不是聊天框等别处）。
        target = Native.GetAncestor(Native.WindowFromPoint(center), Native.GA_ROOT);
        scale = Native.GetScaleForPoint(center.X, center.Y);
        int ignore = Math.Min((int)Math.Round(24 * scale), area.Width / 5); // 忽略右侧滚动条
        int maxRows = (int)Math.Min(30000, MaxPixels / Math.Max(1, area.Width));
        stitcher = new ScrollStitcher(area.Width, area.Height, ignore, maxRows);
    }

    public Task<BitmapSource?> Completion => tcs.Task;
    public int Height => stitcher.Height;
    public int AreaHeight => area.Height;
    public bool Auto => auto;
    public bool Full => stitcher.IsFull;
    public bool Saving => stopping;
    public bool Losing => lost >= 3;
    public bool DoneArmed => doneArmed >= 0 && clock.ElapsedMilliseconds - doneArmed < ConfirmAgainMs;
    public bool WentUp => upAt >= 0 && clock.ElapsedMilliseconds - upAt < 1500;
    public bool Stuck => !auto && !stopping && stitcher.Height > 0 && stitcher.Height <= area.Height &&
                         clock.ElapsedMilliseconds > 3500;

    public void Start()
    {
        clock.Start();

        // 选区白框和四周遮罩保持不动，选区内部透出实时画面；遮罩点击穿透，滚轮直接落到目标窗口。
        foreach (var screen in WinForms.Screen.AllScreens)
        {
            var mask = new ScrollMaskOverlay(screen.Bounds, area);
            masks.Add(mask);
            mask.ShowAtPhysicalBounds();
        }
        hud = new ScrollHudWindow(this, area, scale);
        hud.ShowWindow();
        preview = ScrollPreviewWindow.Beside(area, scale);
        preview?.ShowWindow();

        Interlocked.Exchange(ref lastGrowth, clock.ElapsedMilliseconds);
        worker = new Thread(Loop) { IsBackground = true };
        worker.Start();
        ui.Tick += Tick;
        ui.Start();
    }

    void Tick(object? sender, EventArgs e)
    {
        if (ended) return;
        long now = clock.ElapsedMilliseconds;

        bool esc = (Native.GetAsyncKeyState(Native.VK_ESCAPE) & 0x8000) != 0;
        bool enter = (Native.GetAsyncKeyState(Native.VK_RETURN) & 0x8000) != 0;
        if (((esc && !escDown) || (enter && !enterDown)) && KeysAreOurs())
        {
            if (esc && !escDown)
            {
                Cancel();
            }
            else if (enter && !enterDown)
            {
                Finish();
            }
        }
        escDown = esc;
        enterDown = enter;

        if (auto && !stopping)
        {
            Native.GetCursorPos(out var p);
            if (Math.Abs(p.X - autoAt.X) > 4 || Math.Abs(p.Y - autoAt.Y) > 4)
            {
                auto = false; // 用户动了鼠标，停止自动滚动
            }
            else if (Full || now - Interlocked.Read(ref lastGrowth) > AutoEndMs)
            {
                Finish();
            }
            else if (waiting)
            {
                // 一步一步来：等上一次滚轮之后的稳定帧拼完再发下一步。
                bool got = Interlocked.Read(ref doneT0) > wheelAt;
                if (got || now - wheelAt > WheelTimeout)
                {
                    waiting = false;
                    if (got && lastAdded > 0) idle = 0;
                    else idle++;
                    if (lost >= 2 && wheelDelta < -30) { wheelDelta /= 2; lost = 0; }
                    if (idle >= 3 && now - Interlocked.Read(ref lastGrowth) > 600) Finish();
                    else nextWheel = now + WheelGap;
                }
            }
            else if (now >= nextWheel)
            {
                wheelAt = clock.ElapsedMilliseconds;
                Native.SendWheel(wheelDelta);
                waiting = true;
            }
        }

        hud?.Poll();
        if (preview != null && !stopping && stitcher.Height != previewFor && now - previewAt > 300)
        {
            previewFor = stitcher.Height;
            previewAt = now;
            preview.Update(stitcher);
        }
    }

    bool KeysAreOurs()
    {
        IntPtr fg = Native.GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;
        if (target != IntPtr.Zero && Native.GetAncestor(fg, Native.GA_ROOT) == target) return true;
        Native.GetWindowThreadProcessId(fg, out uint pid);
        return pid == (uint)Environment.ProcessId;
    }

    public void ToggleAuto()
    {
        if (stopping) return;
        auto = !auto;
        if (!auto) return;
        if (!hasCursorWas)
        {
            Native.GetCursorPos(out cursorWas);
            hasCursorWas = true;
        }
        autoAt = new Native.POINT { X = area.X + area.Width / 2, Y = area.Y + area.Height / 2 };
        Native.SetCursorPos(autoAt.X, autoAt.Y);
        Interlocked.Exchange(ref lastGrowth, clock.ElapsedMilliseconds);
        nextWheel = clock.ElapsedMilliseconds + 60;
        waiting = false;
        idle = 0;
        wheelDelta = area.Height < 300 ? -60 : -120;
        hud?.Poll();
    }

    public void Finish()
    {
        if (stopping) return;
        // 一屏都没滚动时，第一次点「完成」只提示，再点一次才按单屏截图保存。
        if (!auto && stitcher.Height <= area.Height)
        {
            if (!DoneArmed)
            {
                doneArmed = clock.ElapsedMilliseconds;
                return;
            }
        }
        End();
    }

    public void Cancel()
    {
        if (stopping) return;
        cancelled = true;
        End();
    }

    void End()
    {
        if (stopping) return;
        stopping = true;
        auto = false;
    }

    void Loop()
    {
        Thread.Sleep(180); // 等标注窗口和覆盖层彻底消失
        try
        {
            using var grabber = new RegionGrabber(area.Width, area.Height);
            int len = area.Width * area.Height;
            int[]? buf = new int[len], alt = null;
            while (!stopping)
            {
                long t0 = clock.ElapsedMilliseconds;
                grabber.Grab(area.X, area.Y, buf);
                bool settled = true;
                if (auto)
                {
                    // 平滑滚动动画期间等连续两帧完全相同再拼接。
                    if (alt == null) alt = new int[len];
                    for (int k = 0; k < 12 && !stopping; k++)
                    {
                        Thread.Sleep(25);
                        grabber.Grab(area.X, area.Y, alt);
                        settled = SameFrame(buf, alt);
                        (buf, alt) = (alt, buf);
                        if (settled) break;
                    }
                }

                var r = ScrollStitcher.Result.Same;
                int added = 0;
                if (settled)
                {
                    int[]? free = stitcher.Add(buf, out r, out added);
                    buf = free ?? new int[len];
                }
                if (added > 0)
                {
                    lost = 0;
                    Interlocked.Exchange(ref lastGrowth, clock.ElapsedMilliseconds);
                }
                else if (r == ScrollStitcher.Result.Lost)
                {
                    lost++;
                }
                else if (r == ScrollStitcher.Result.Up)
                {
                    Interlocked.Exchange(ref upAt, clock.ElapsedMilliseconds);
                }
                lastAdded = added;
                Interlocked.Exchange(ref doneT0, t0);

                int wait = Interval - (int)(clock.ElapsedMilliseconds - t0);
                if (wait > 0) Thread.Sleep(wait);
            }
        }
        catch (Exception ex)
        {
            ConfigStore.Log("滚动截屏抓取失败", ex);
        }

        int[]? pixels = null;
        int pw = 0, ph = 0;
        if (!cancelled && stitcher.Height > 0)
        {
            try { pixels = stitcher.ComposePixels(out pw, out ph); }
            catch (Exception ex)
            {
                ConfigStore.Log("滚动截屏合成失败", ex);
            }
        }
        dispatcher.BeginInvoke(new Action(() => Done(pixels, pw, ph)));
    }

    static bool SameFrame(int[] a, int[] b)
    {
        for (int i = 0; i < a.Length; i++)
            if (((a[i] ^ b[i]) & 0xFFFFFF) != 0) return false;
        return true;
    }

    void Done(int[]? pixels, int pw, int ph)
    {
        if (ended) return;
        ended = true;
        ui.Stop();

        if (hasCursorWas)
        {
            Native.GetCursorPos(out var p);
            if (Math.Abs(p.X - autoAt.X) <= 4 && Math.Abs(p.Y - autoAt.Y) <= 4)
                Native.SetCursorPos(cursorWas.X, cursorWas.Y);
        }

        try { hud?.Close(); } catch { }
        hud = null;
        try { preview?.Close(); } catch { }
        preview = null;
        foreach (var mask in masks)
        {
            try { mask.Close(); } catch { }
        }
        masks.Clear();

        BitmapSource? image = null;
        if (pixels != null && pw > 0 && ph > 0)
        {
            try
            {
                image = BitmapSource.Create(pw, ph, 96, 96, PixelFormats.Bgr32, null, pixels, pw * 4);
                image.Freeze();
            }
            catch (Exception ex)
            {
                ConfigStore.Log("滚动截屏构造图像失败", ex);
            }
        }
        tcs.TrySetResult(image);
    }
}

/// <summary>滚动截屏时的选区遮罩：点击穿透，选区挖空透出实时画面，四周压暗。</summary>
internal sealed class ScrollMaskOverlay : Window
{
    readonly System.Drawing.Rectangle _monitor;
    readonly Int32Rect _region;
    readonly System.Windows.Shapes.Path _mask;
    readonly System.Windows.Shapes.Rectangle _border;

    public ScrollMaskOverlay(System.Drawing.Rectangle monitor, Int32Rect region)
    {
        _monitor = monitor;
        _region = region;

        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        ShowActivated = false;
        AllowsTransparency = true;
        Background = Brushes.Transparent;

        _mask = new System.Windows.Shapes.Path
        {
            Fill = new SolidColorBrush(Color.FromArgb(0x99, 0, 0, 0)),
            IsHitTestVisible = false,
        };
        _border = new System.Windows.Shapes.Rectangle
        {
            Stroke = Brushes.White,
            StrokeThickness = 2,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
        };

        var canvas = new Canvas { IsHitTestVisible = false };
        canvas.Children.Add(_mask);
        canvas.Children.Add(_border);
        Content = canvas;

        SizeChanged += (_, _) => Redraw();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        long ex = Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE).ToInt64();
        ex |= Native.WS_EX_TRANSPARENT | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW;
        Native.SetWindowLongPtr(hwnd, Native.GWL_EXSTYLE, new IntPtr(ex));
    }

    public void ShowAtPhysicalBounds()
    {
        new WindowInteropHelper(this).EnsureHandle();
        ApplyBounds();
        Show();
        ApplyBounds();
        Dispatcher.BeginInvoke(new Action(() =>
        {
            ApplyBounds();
            UpdateLayout();
            Redraw();
        }), DispatcherPriority.Loaded);
    }

    void ApplyBounds()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        Native.SetWindowPos(hwnd, Native.HWND_TOPMOST,
            _monitor.Left, _monitor.Top, _monitor.Width, _monitor.Height, Native.SWP_NOACTIVATE);
    }

    void Redraw()
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 1 || h <= 1) return;

        double sx = w / _monitor.Width;
        double sy = h / _monitor.Height;

        int lx = Math.Max(_region.X, _monitor.Left);
        int ly = Math.Max(_region.Y, _monitor.Top);
        int rx = Math.Min(_region.X + _region.Width, _monitor.Right);
        int ry = Math.Min(_region.Y + _region.Height, _monitor.Bottom);
        bool cross = rx > lx && ry > ly;

        var geometry = new GeometryGroup { FillRule = FillRule.EvenOdd };
        geometry.Children.Add(new RectangleGeometry(new Rect(0, 0, w, h)));
        if (cross)
        {
            // 选区外扩 1 DIP，让遮罩边缘抗锯齿落在截取范围之外，避免污染截图像素。
            double x = Math.Max(0, (lx - _monitor.Left) * sx - 1);
            double y = Math.Max(0, (ly - _monitor.Top) * sy - 1);
            double x2 = Math.Min(w, (rx - _monitor.Left) * sx + 1);
            double y2 = Math.Min(h, (ry - _monitor.Top) * sy + 1);
            var hole = new Rect(x, y, Math.Max(0, x2 - x), Math.Max(0, y2 - y));
            if (hole.Width > 0 && hole.Height > 0)
            {
                geometry.Children.Add(new RectangleGeometry(hole));
                _border.Visibility = Visibility.Visible;
                _border.Width = hole.Width + 4;
                _border.Height = hole.Height + 4;
                Canvas.SetLeft(_border, hole.X - 2);
                Canvas.SetTop(_border, hole.Y - 2);
            }
            else
            {
                _border.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            _border.Visibility = Visibility.Collapsed;
        }
        _mask.Data = geometry;
    }
}

/// <summary>滚动截屏 HUD：显示已拼高度和状态，提供「自动」「完成」「取消」。</summary>
internal sealed class ScrollHudWindow : Window
{
    const double HudWidth = 480;
    const double HudHeight = 56;

    readonly ScrollSession _session;
    readonly Int32Rect _area;
    readonly double _scale;
    readonly TextBlock _heightText;
    readonly TextBlock _stateText;
    readonly Button _autoButton;
    readonly Button _doneButton;
    readonly Button _cancelButton;
    string _shownHeight = "", _shownState = "";
    bool _shownAuto, _shownSaving;

    public ScrollHudWindow(ScrollSession session, Int32Rect area, double scale)
    {
        _session = session;
        _area = area;
        _scale = scale;

        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        ShowActivated = false;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Width = HudWidth;
        Height = HudHeight;

        _heightText = new TextBlock
        {
            Foreground = Brushes.White,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Text = "准备中…",
        };
        _stateText = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(0xB8, 0xB8, 0xB8)),
            FontSize = 11.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Text = "滚动页面 · Enter 或「完成」结束",
        };
        _autoButton = MakeButton("自动", () => _session.ToggleAuto(), false);
        _doneButton = MakeButton("完成", () => _session.Finish(), true);
        _cancelButton = MakeButton("取消", () => _session.Cancel(), false);

        var status = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Width = 246,
        };
        status.Children.Add(_heightText);
        status.Children.Add(_stateText);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
        };
        buttons.Children.Add(_autoButton);
        buttons.Children.Add(_doneButton);
        buttons.Children.Add(_cancelButton);

        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(status);
        panel.Children.Add(buttons);

        Content = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(Color.FromArgb(0xE8, 0x1E, 0x1E, 0x20)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x44, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14, 8, 10, 8),
            Child = panel,
        };

        Loaded += (_, _) => Place();
    }

    static Button MakeButton(string text, Action onClick, bool primary)
    {
        var button = new Button
        {
            Content = text,
            Foreground = Brushes.White,
            Background = new SolidColorBrush(primary ? Color.FromRgb(0x1E, 0x90, 0xFF) : Color.FromRgb(0x3C, 0x3C, 0x3C)),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(0, 0, 6, 0),
            MinWidth = primary ? 62 : 56,
            FontWeight = primary ? FontWeights.SemiBold : FontWeights.Normal,
            Cursor = Cursors.Hand,
        };
        button.Click += (_, _) => onClick();
        return button;
    }

    public void ShowWindow()
    {
        new WindowInteropHelper(this).EnsureHandle();
        Show();
        Place();
        Dispatcher.BeginInvoke(new Action(Place), DispatcherPriority.Loaded);
    }

    void Place()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        var scr = WinForms.Screen.FromRectangle(new System.Drawing.Rectangle(
            _area.X, _area.Y, _area.Width, _area.Height));
        var wa = scr.WorkingArea;
        int pw = (int)Math.Round(HudWidth * _scale);
        int ph = (int)Math.Round(HudHeight * _scale);
        int gap = (int)Math.Round(14 * _scale);

        int x = _area.X + (_area.Width - pw) / 2;
        int y = _area.Y + _area.Height + gap;
        if (y + ph > wa.Bottom) y = _area.Y - ph - gap;
        if (y < wa.Top) y = _area.Y + _area.Height - ph - gap; // 选区占满屏幕时放在内部（分层窗口不会被截进画面）
        x = Math.Max(wa.Left + gap, Math.Min(wa.Right - pw - gap, x));
        Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, x, y, pw, ph, Native.SWP_NOACTIVATE);
    }

    public void Poll()
    {
        string h = HeightText(_session.Height, _session.AreaHeight);
        string state = StateText();
        bool saving = _session.Saving;
        if (h == _shownHeight && state == _shownState && saving == _shownSaving && _session.Auto == _shownAuto)
            return;
        _shownHeight = h;
        _shownState = state;
        _shownSaving = saving;
        _shownAuto = _session.Auto;

        _heightText.Text = h;
        _stateText.Text = state;
        _autoButton.Content = _session.Auto ? "暂停" : "自动";
        _autoButton.IsEnabled = !saving;
        _doneButton.IsEnabled = !saving;
        _cancelButton.IsEnabled = !saving;
    }

    static string HeightText(int h, int areaHeight)
    {
        if (h <= 0) return "准备中…";
        double screens = (double)h / Math.Max(1, areaHeight);
        string sc = screens < 1.05 ? "1 屏" : screens.ToString("0.#", CultureInfo.InvariantCulture) + " 屏";
        return sc + " · " + h.ToString("N0", CultureInfo.InvariantCulture) + " px";
    }

    string StateText()
    {
        if (_session.Saving) return "正在生成…";
        if (_session.DoneArmed) return "未滚动 · 再点「完成」保存单屏";
        if (_session.Full) return "已达最大高度";
        if (_session.WentUp) return "仅支持向下滚动";
        if (_session.Losing) return "滚动太快，放慢一些";
        if (_session.Auto) return "正在自动滚动…";
        if (_session.Stuck) return "没有滚动？点「自动」";
        return "滚动页面 · Enter 或「完成」结束";
    }
}

/// <summary>滚动截屏的实时预览：贴在选区旁边显示已拼出的长图缩略图，点击穿透。</summary>
internal sealed class ScrollPreviewWindow : Window
{
    const double CardWidth = 132;
    const double Inset = 8;

    readonly double _scale;
    readonly int _px, _py, _pw, _ph;
    readonly Image _image = new()
    {
        Stretch = Stretch.Fill,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Top,
    };

    ScrollPreviewWindow(int x, int y, int w, int h, double scale)
    {
        _scale = scale;
        _px = x;
        _py = y;
        _pw = w;
        _ph = h;

        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        ShowActivated = false;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Width = CardWidth;
        Height = h / scale;

        Content = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.FromArgb(0xE8, 0x1E, 0x1E, 0x20)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x44, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(Inset),
            Child = _image,
        };
    }

    public static ScrollPreviewWindow? Beside(Int32Rect area, double scale)
    {
        var scr = WinForms.Screen.FromRectangle(new System.Drawing.Rectangle(
            area.X, area.Y, area.Width, area.Height));
        var wa = scr.WorkingArea;
        int cardW = (int)Math.Round(CardWidth * scale);
        int gap = (int)Math.Round(14 * scale);
        int cardH = Math.Min(area.Height, wa.Height - 2 * gap);
        if (cardH < (int)(120 * scale)) return null;
        int y = Math.Max(wa.Top + gap, Math.Min(area.Y, wa.Bottom - gap - cardH));
        if (area.X + area.Width + gap + cardW <= wa.Right)
            return new ScrollPreviewWindow(area.X + area.Width + gap, y, cardW, cardH, scale);
        if (area.X - gap - cardW >= wa.Left)
            return new ScrollPreviewWindow(area.X - gap - cardW, y, cardW, cardH, scale);
        return null;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        long ex = Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE).ToInt64();
        ex |= Native.WS_EX_TRANSPARENT | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW;
        Native.SetWindowLongPtr(hwnd, Native.GWL_EXSTYLE, new IntPtr(ex));
    }

    public void ShowWindow()
    {
        new WindowInteropHelper(this).EnsureHandle();
        ApplyBounds();
        Show();
        ApplyBounds();
    }

    void ApplyBounds()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, _px, _py, _pw, _ph, Native.SWP_NOACTIVATE);
    }

    public void Update(ScrollStitcher stitcher)
    {
        int inset = (int)Math.Round(Inset * _scale);
        int maxW = _pw - 2 * inset;
        int maxH = _ph - 2 * inset;
        if (maxW < 1 || maxH < 1) return;
        int[]? px = stitcher.Thumb(maxW, maxH, out int tw, out int th);
        if (px == null) return;
        var image = BitmapSource.Create(tw, th, 96, 96, PixelFormats.Bgr32, null, px, tw * 4);
        image.Freeze();
        _image.Source = image;
        _image.Width = tw / _scale;
        _image.Height = th / _scale;
    }
}

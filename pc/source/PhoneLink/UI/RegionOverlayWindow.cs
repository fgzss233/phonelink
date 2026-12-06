using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;
using WpfCursors = System.Windows.Input.Cursors;
using WpfPoint = System.Windows.Point;
using WpfMouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace PhoneLink;

/// <summary>
/// 桌面共享区域框（运行时常驻）：开启共享后浮在桌面上，框内画面即传输内容。
/// 布局（DIP）= 顶条 BarH（拖动移动/尺寸提示/关闭）+ 左右下包边 Frame（拖动缩放）+ 中央挖空（=传输区域）。
/// 全部装饰都画在传输区域之外：DDA 抓的是合成后的桌面，画进区域内的像素会被推给对方。
/// 穿透：按光标位置轮询切换 WS_EX_TRANSPARENT——光标在顶条/包边上窗口可命中，其余鼠标穿透
/// （框内内容照常操作）；中央挖空区没有任何可命中元素。
/// 拖动/缩放一律用屏幕坐标（PointToScreen）算位移：窗口自身在移动，窗口相对坐标会随移动漂移。
/// 位置/尺寸变化→onRegionChanged（物理像素 [x,y,w,h]=DIP×dpi）即时注入共享源（拖动中限速、松手必达）。
/// 每次打开都是默认框（与输出画布 1:1、主屏居中），不记忆上次的位置和大小。
/// 传输区域钳制在主屏内（DDA 只抓主屏），包边允许出屏。
/// 注：本工程同时启用 WPF 与 WinForms 的全局 using，Point/Color/Brushes/Cursors/Button 等类型名二义，须别名或全限定。
/// </summary>
public sealed class RegionOverlayWindow : Window
{
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT pt);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hWnd, int index);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr hWnd, int index, int value);
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    const int GWL_EXSTYLE = -20;
    const int WS_EX_TRANSPARENT = 0x20;

    const double BarH = 28;      // 顶条高：拖动移动
    // 左右下包边宽：拖动缩放（右下角双向）。取 12 而非 10：它在 100/125/150/175% 缩放下都是整数
    // 物理像素，区域边缘落在整像素上，上报的传输区域与框的可见边缘一致
    const double Frame = 12;
    const int MinRegionW = DesktopVcamSource.MinRegionW, MinRegionH = DesktopVcamSource.MinRegionH;   // 传输区域下限（物理像素），与采样侧共用
    static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(40);     // 穿透态轮询
    static readonly TimeSpan NotifyInterval = TimeSpan.FromMilliseconds(33);   // 拖动中区域通知限速

    [Flags] enum Edges { None = 0, Left = 1, Right = 2, Bottom = 4 }

    readonly Action<int[]> _onRegionChanged;
    double _dpi;
    readonly double _scrW, _scrH;        // 主屏尺寸（DIP）
    IntPtr _hwnd;
    readonly System.Windows.Threading.DispatcherTimer _poll;
    bool _through = true;
    // 初值取"刚过限速窗"：不能取 long.MinValue——相减会溢出成负数，首次通知被限速吞掉，
    // 共享源就拿不到区域
    long _lastNotifyMs = Environment.TickCount64 - (long)NotifyInterval.TotalMilliseconds;

    bool _dragging;
    Edges _edges;                        // None=整体移动
    WpfPoint _cursor0;                   // 按下时光标（屏幕 DIP）
    double _left0, _top0, _w0, _h0;      // 按下时窗口几何

    readonly TextBlock _hint;
    readonly Border _bar, _leftBand, _rightBand, _bottomBand, _corner;

    public RegionOverlayWindow(double dpi, Action<int[]> onRegionChanged)
    {
        _dpi = dpi > 0 ? dpi : 1.0;
        _onRegionChanged = onRegionChanged;
        _scrW = SystemParameters.PrimaryScreenWidth;
        _scrH = SystemParameters.PrimaryScreenHeight;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = WpfBrushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Focusable = false;
        ResizeMode = ResizeMode.NoResize;

        var bandBrush = new SolidColorBrush(WpfColor.FromArgb(0xD9, 0x1A, 0x1B, 0x1E));
        var ink = new SolidColorBrush(WpfColor.FromRgb(0xE8, 0xEA, 0xEE));

        _hint = new TextBlock
        {
            Foreground = ink,
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = System.Windows.VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 8, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
            IsHitTestVisible = false,
        };
        var close = new Border
        {
            Width = 28,
            Background = WpfBrushes.Transparent,
            Cursor = WpfCursors.Hand,
            Child = new TextBlock
            {
                Text = "✕",
                Foreground = ink,
                FontSize = 12,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = System.Windows.VerticalAlignment.Center,
                IsHitTestVisible = false,
            },
        };
        close.MouseLeftButtonDown += (_, e) => e.Handled = true;   // 不冒泡到顶条（否则会触发拖动）
        close.MouseLeftButtonUp += (_, _) => Close();
        var barContent = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(close, Dock.Right);
        barContent.Children.Add(close);
        barContent.Children.Add(_hint);
        _bar = new Border { Background = bandBrush, CornerRadius = new CornerRadius(6, 6, 0, 0), Child = barContent };
        _leftBand = new Border { Background = bandBrush };
        _rightBand = new Border { Background = bandBrush };
        _bottomBand = new Border { Background = bandBrush, CornerRadius = new CornerRadius(0, 0, 6, 0) };
        _corner = new Border
        {
            Background = new SolidColorBrush(WpfColor.FromArgb(0x73, 0x4A, 0x8A, 0xD6)),
            CornerRadius = new CornerRadius(0, 0, 6, 0),
        };
        // accent 描边画在传输区域外侧 1px（负外边距）——区域内不能有任何覆盖像素
        var outline = new Border
        {
            Margin = new Thickness(-1),
            BorderBrush = new SolidColorBrush(WpfColor.FromRgb(0x4A, 0x8A, 0xD6)),
            BorderThickness = new Thickness(1),
            IsHitTestVisible = false,
        };

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(BarH) });
        root.RowDefinitions.Add(new RowDefinition());
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(Frame) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Frame) });
        root.ColumnDefinitions.Add(new ColumnDefinition());
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Frame) });
        root.Children.Add(_leftBand);
        root.Children.Add(Placed(_rightBand, 1, 2));
        root.Children.Add(Placed(_bottomBand, 2, 0, colSpan: 2));
        root.Children.Add(Placed(_corner, 2, 2));
        root.Children.Add(Placed(_bar, 0, 0, colSpan: 3));
        root.Children.Add(Placed(outline, 1, 1));
        Content = root;

        Hook(_bar, Edges.None, WpfCursors.SizeAll);
        Hook(_leftBand, Edges.Left, WpfCursors.SizeWE);
        Hook(_rightBand, Edges.Right, WpfCursors.SizeWE);
        Hook(_bottomBand, Edges.Bottom, WpfCursors.SizeNS);
        Hook(_corner, Edges.Right | Edges.Bottom, WpfCursors.SizeNWSE);

        _poll = new System.Windows.Threading.DispatcherTimer { Interval = PollInterval };
        _poll.Tick += (_, _) => PollCursor();
        Closed += (_, _) => _poll.Stop();
        LayoutDefault();
    }

    static T Placed<T>(T el, int row, int col, int colSpan = 1) where T : UIElement
    {
        Grid.SetRow(el, row);
        Grid.SetColumn(el, col);
        if (colSpan > 1) Grid.SetColumnSpan(el, colSpan);
        return el;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        // 点区域框不抢走当前应用的键盘焦点（ShowActivated=false 只管显示时不激活，鼠标点击默认仍会激活窗口）
        (PresentationSource.FromVisual(this) as HwndSource)?.AddHook(WndProc);
        // 以本窗口句柄的实际 DPI 为准（传入值取自主窗口，多屏异缩放时可能不同）
        double actual = (PresentationSource.FromVisual(this) as HwndSource)?.CompositionTarget?.TransformToDevice.M11 ?? _dpi;
        if (Math.Abs(actual - _dpi) > 0.01)
        {
            _dpi = actual;
            LayoutDefault();
        }
        SetThrough(true);
        _poll.Start();
        FireChanged(false);   // 把初始区域交给共享源：在此之前共享源不抓屏、只压黑
    }

    const int WM_MOUSEACTIVATE = 0x0021;
    const int MA_NOACTIVATE = 3;

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WM_MOUSEACTIVATE) return IntPtr.Zero;
        handled = true;
        return (IntPtr)MA_NOACTIVATE;
    }

    // ---------------- 几何：传输区域（物理像素）↔ 窗口（DIP） ----------------

    int Px(double dip) => (int)Math.Round(dip * _dpi);

    /// <summary>按传输区域摆放窗口：区域钳制在主屏内；包边/顶条允许出屏（区域可贴屏幕边缘）。</summary>
    void LayoutFromRegion(int px, int py, int pw, int ph)
    {
        double rw = Math.Min(pw / _dpi, _scrW);
        double rh = Math.Min(ph / _dpi, _scrH);
        double rx = Math.Clamp(px / _dpi, 0, _scrW - rw);
        double ry = Math.Clamp(py / _dpi, 0, _scrH - rh);
        Width = rw + 2 * Frame;
        Height = rh + BarH + Frame;
        Left = rx - Frame;
        Top = ry - BarH;
    }

    /// <summary>默认框：与输出画布 1:1（屏幕像素不被缩放），在主屏居中。</summary>
    void LayoutDefault()
    {
        int w = DesktopVcamSource.OutH, h = DesktopVcamSource.OutW;   // 画布是旋转过的竖帧，横向 1:1 即 OutH×OutW
        LayoutFromRegion((int)((_scrW * _dpi - w) / 2), (int)((_scrH * _dpi - h) / 2), w, h);
    }

    // ---------------- 鼠标穿透（把手区=窗口内、传输区域外） ----------------

    void PollCursor()
    {
        if (_dragging) return;   // 拖动中保持可命中
        GetCursorPos(out var p);
        double mx = p.X / _dpi, my = p.Y / _dpi;
        bool inWindow = mx >= Left && mx < Left + Width && my >= Top && my < Top + Height;
        bool inRegion = mx >= Left + Frame && mx < Left + Width - Frame &&
                        my >= Top + BarH && my < Top + Height - Frame;
        bool handle = inWindow && !inRegion;
        if (handle == _through) SetThrough(!handle);
    }

    void SetThrough(bool through)
    {
        _through = through;
        if (_hwnd == IntPtr.Zero) return;
        int style = GetWindowLong(_hwnd, GWL_EXSTYLE);
        SetWindowLong(_hwnd, GWL_EXSTYLE, through ? style | WS_EX_TRANSPARENT : style & ~WS_EX_TRANSPARENT);
    }

    // ---------------- 拖动移动 / 边线缩放 ----------------

    void Hook(FrameworkElement el, Edges edges, System.Windows.Input.Cursor cursor)
    {
        el.Cursor = cursor;
        el.MouseLeftButtonDown += (_, e) => OnDragStart(el, edges, e);
        el.MouseMove += (_, e) => OnDragMove(e);
        el.MouseLeftButtonUp += (_, _) => EndDrag();
        el.LostMouseCapture += (_, _) => EndDrag();
    }

    WpfPoint CursorScreen(WpfMouseEventArgs e)
    {
        var s = PointToScreen(e.GetPosition(this));   // 物理像素（按窗口句柄实际位置换算）
        return new WpfPoint(s.X / _dpi, s.Y / _dpi);
    }

    void OnDragStart(FrameworkElement el, Edges edges, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_dragging) return;
        // 先拿鼠标捕获再进入拖动态：没捕获时光标一移出把手区就收不到移动事件，拖动会"粘"在原地
        if (!el.CaptureMouse()) return;
        _dragging = true;
        _edges = edges;
        _cursor0 = CursorScreen(e);
        _left0 = Left; _top0 = Top; _w0 = Width; _h0 = Height;
        e.Handled = true;
    }

    void OnDragMove(WpfMouseEventArgs e)
    {
        if (!_dragging) return;
        if (e.LeftButton != System.Windows.Input.MouseButtonState.Pressed) { EndDrag(); return; }
        var c = CursorScreen(e);
        double dx = c.X - _cursor0.X, dy = c.Y - _cursor0.Y;
        double minRw = MinRegionW / _dpi, minRh = MinRegionH / _dpi;
        double rx0 = _left0 + Frame, ry0 = _top0 + BarH;          // 按下时传输区域左上（屏幕 DIP）
        double rw0 = _w0 - 2 * Frame, rh0 = _h0 - BarH - Frame;   // 按下时传输区域尺寸

        if (_edges == Edges.None)
        {
            Left = Math.Clamp(rx0 + dx, 0, _scrW - rw0) - Frame;
            Top = Math.Clamp(ry0 + dy, 0, _scrH - rh0) - BarH;
        }
        else
        {
            if ((_edges & Edges.Left) != 0)
            {
                double rw = Math.Clamp(rw0 - dx, minRw, rw0 + rx0);   // 左缘不出屏
                Left = _left0 + (rw0 - rw);
                Width = rw + 2 * Frame;
            }
            if ((_edges & Edges.Right) != 0)
                Width = Math.Clamp(rw0 + dx, minRw, _scrW - rx0) + 2 * Frame;
            if ((_edges & Edges.Bottom) != 0)
                Height = Math.Clamp(rh0 + dy, minRh, _scrH - ry0) + BarH + Frame;
        }
        FireChanged(false);
    }

    void EndDrag()
    {
        if (!_dragging) return;
        _dragging = false;
        System.Windows.Input.Mouse.Capture(null);
        FireChanged(true);
    }

    // ---------------- 区域回调 ----------------

    /// <summary>更新顶条提示并按需通知共享源。</summary>
    /// <param name="force">拖动/缩放结束时为 true：绕过限速，保证最终区域一定送达
    /// （鼠标移动事件可达 100Hz+，拖动过程按 NotifyInterval 限速）。</param>
    void FireChanged(bool force)
    {
        int x = Px(Left + Frame), y = Px(Top + BarH);
        int w = Math.Max(MinRegionW, Px(Width - 2 * Frame));
        int h = Math.Max(MinRegionH, Px(Height - BarH - Frame));
        // 放大率基数=输出画布（竖帧旋转后的横向尺寸 OutH×OutW）
        double zoom = Math.Min((double)DesktopVcamSource.OutH / w, (double)DesktopVcamSource.OutW / h);
        string readability = zoom >= 1.6 ? "正文清晰" : zoom >= 1.2 ? "正文可读" : zoom >= 0.8 ? "大字可读" : "偏小";
        _hint.Text = $"共享区域 {w}×{h} · 放大 {zoom:F2}× · {readability}";
        if (!force && Environment.TickCount64 - _lastNotifyMs < NotifyInterval.TotalMilliseconds) return;
        _lastNotifyMs = Environment.TickCount64;
        _onRegionChanged(new[] { x, y, w, h });
    }
}

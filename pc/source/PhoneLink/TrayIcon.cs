using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace PhoneLink;

/// <summary>
/// 托盘图标（WinForms NotifyIcon，WPF 消息泵下工作）：常驻入口。
/// 主窗口关闭=缩到托盘；双击或菜单"打开主窗口"恢复；三色状态灯（图标重绘）。
/// </summary>
public sealed class TrayIcon : IDisposable
{
    readonly NotifyIcon _tray = new();
    Icon? _baseIcon;                 // 原始图标（状态灯重绘的底版）
    string _lampKey = "";            // 去重：同色不重绘

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public TrayIcon(Action open, Action reconnect, Action exit,
        Action? controlPhone = null)
    {
        try
        {
            _baseIcon = System.Drawing.Icon.ExtractAssociatedIcon(System.Windows.Forms.Application.ExecutablePath);
            _tray.Icon = _baseIcon;
        }
        catch { _tray.Icon = SystemIcons.Application; }
        _tray.Text = "PhoneLink";
        var menu = new ContextMenuStrip();
        menu.Items.Add("打开主窗口", null, (_, _) => open());
        menu.Items.Add("立即重连", null, (_, _) => reconnect());
        if (controlPhone != null) menu.Items.Add("控制手机", null, (_, _) => controlPhone());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) => exit());
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => open();
        _tray.Visible = true;
    }

    public void SetStatus(string text) => _tray.Text = text.Length <= 63 ? text : text[..63];

    /// <summary>三色状态灯：在原图标角部叠一个实心圆点。
    /// 颜色语义与状态胶囊一致：绿=推流中、琥珀=等待/降级、红=断开。同色不重绘。</summary>
    public void SetLamp(string key, byte r, byte g, byte b)
    {
        if (_lampKey == key || _baseIcon == null) return;
        _lampKey = key;
        try
        {
            // 尺寸跟系统小图标规格走（100% DPI=16、125%=20、150%=24）——写死 16 会被
            // Explorer 放大发糊。必须用会缩放的 DrawIcon+高质量插值（32px 源缩到 16px）。
            int size = SystemInformation.SmallIconSize.Width is > 8 and < 64 ? SystemInformation.SmallIconSize.Width : 16;
            using var bmp = new System.Drawing.Bitmap(size, size);
            using (var gfx = System.Drawing.Graphics.FromImage(bmp))
            {
                gfx.Clear(System.Drawing.Color.Transparent);
                gfx.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                gfx.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                gfx.DrawIcon(_baseIcon, new System.Drawing.Rectangle(0, 0, size, size));
                // 圆点直径按画布比例（16→5px、20→6px、24→8px），右下角留 1px 边距
                int d = Math.Max(4, size * 5 / 16);
                int o = size - d - 1;
                using var brush = new System.Drawing.SolidBrush(
                    System.Drawing.Color.FromArgb(255, r, g, b));
                gfx.FillEllipse(brush, o, o, d, d);
                using var pen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(60, 0, 0, 0));
                gfx.DrawEllipse(pen, o, o, d, d);
            }
            var old = _tray.Icon;
            _tray.Icon = System.Drawing.Icon.FromHandle(bmp.GetHicon());
            if (old != null && !ReferenceEquals(old, _baseIcon) && old.Handle != IntPtr.Zero)
                DestroyIcon(old.Handle);   // 释放上一轮重绘图标，避免句柄累积
        }
        catch { /* 重绘失败保持原图标 */ }
    }

    public void Dispose()
    {
        _tray.Visible = false;
        var cur = _tray.Icon;
        _tray.Dispose();
        if (cur != null && !ReferenceEquals(cur, _baseIcon) && cur.Handle != IntPtr.Zero)
            DestroyIcon(cur.Handle);   // 释放最后一张重绘图标句柄
        _baseIcon?.Dispose();
    }
}

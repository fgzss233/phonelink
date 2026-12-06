using System.Windows;

namespace PhoneLink;

/// <summary>
/// VB-Cable 首启引导弹窗：说明 → 用户点「立即安装」→ 提权拉起官方安装器 →
/// 等待完成自动关窗并通知结果。视觉与 MainWindow.ShowDesktopShareConfirm 同款
/// （Surface 卡+投影）。安装等待期按钮禁用、Esc 失效（官方窗口是另一进程，不受模态影响）。
/// System.Windows 全限定写法与 MainWindow 对话框一致（WinForms 同名类型歧义规避）。
/// </summary>
public class CableSetupDialog : Window
{
    bool _installing;

    /// <param name="owner">主窗口。</param>
    /// <param name="onInstalled">设备确认到场后的附加动作（如自动补开麦克风），主线程回调。</param>
    public static void Show(Window owner, Action? onInstalled = null)
    {
        var dlg = new CableSetupDialog { Owner = owner };
        dlg.Build(onInstalled);
        dlg.ShowDialog();
    }

    void Build(Action? onInstalled)
    {
        var btns = new System.Windows.Controls.StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0),
        };
        var later = new System.Windows.Controls.Button
        {
            Content = "稍后", Style = (Style)FindResource("Btn"),
            MinWidth = 96, Margin = new Thickness(8, 0, 0, 0),
        };
        var install = new System.Windows.Controls.Button
        {
            Content = "立即安装", Style = (Style)FindResource("HotBtn"),
            IsDefault = true, MinWidth = 96, Margin = new Thickness(8, 0, 0, 0),
        };
        btns.Children.Add(later);
        btns.Children.Add(install);

        var body = new System.Windows.Controls.TextBlock
        {
            Text = "麦克风功能需要虚拟声卡（VB-Cable，VB-Audio 出品的免费组件）才能落地为系统设备「PhoneLink Mic」。\n\n点击「立即安装」会弹出 VB-Audio 官方安装窗口，请在其中点击 Install Driver，完成后这里会自动继续（期间可能出现系统授权提示，请允许）。",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 18,
            Foreground = (System.Windows.Media.Brush)FindResource("Ink2Brush"),
            Margin = new Thickness(45, 12, 4, 0),
        };

        var head = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        head.Children.Add(new System.Windows.Controls.Border
        {
            Width = 34, Height = 34, CornerRadius = new System.Windows.CornerRadius(10),
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x1E, 0x4A, 0x8A, 0xD6)),
            Child = new System.Windows.Shapes.Path
            {
                // 小喇叭图标
                Data = System.Windows.Media.Geometry.Parse(
                    "M2.5,7 H5.5 L9,4 V16 L5.5,13 H2.5 A0.8,0.8 0 0 1 1.7,12.2 V7.8 A0.8,0.8 0 0 1 2.5,7 Z M11.5,6.5 A4,4 0 0 1 11.5,13.5"),
                Stroke = (System.Windows.Media.Brush)FindResource("AccentBrush"),
                StrokeThickness = 1.4,
                StrokeStartLineCap = System.Windows.Media.PenLineCap.Round,
                StrokeEndLineCap = System.Windows.Media.PenLineCap.Round,
                StrokeLineJoin = System.Windows.Media.PenLineJoin.Round,
                Width = 16, Height = 16,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = System.Windows.VerticalAlignment.Center,
            },
        });
        head.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = "安装虚拟声卡",
            FontSize = 15,
            FontWeight = System.Windows.FontWeights.SemiBold,
            Foreground = (System.Windows.Media.Brush)FindResource("InkBrush"),
            VerticalAlignment = System.Windows.VerticalAlignment.Center,
            Margin = new Thickness(11, 0, 0, 0),
        });

        var panel = new System.Windows.Controls.StackPanel();
        panel.Children.Add(head);
        panel.Children.Add(body);
        panel.Children.Add(btns);

        var card = new System.Windows.Controls.Border
        {
            Background = (System.Windows.Media.Brush)FindResource("SurfaceBrush"),
            BorderBrush = (System.Windows.Media.Brush)FindResource("RuleBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new System.Windows.CornerRadius(14),
            Padding = new Thickness(22, 18, 22, 18),
            Margin = new Thickness(16),
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 22, ShadowDepth = 2, Direction = 270, Opacity = 0.5,
            },
        };
        card.Child = panel;

        Title = "PhoneLink";
        Width = 470;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Content = card;
        KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape && !_installing) Close(); };
        Loaded += (_, _) => install.Focus();

        later.Click += (_, _) => Close();
        install.Click += (_, _) =>
        {
            if (_installing) return;
            _installing = true;
            later.IsEnabled = false;
            install.IsEnabled = false;
            install.Content = "等待安装…";
            body.Text = "已拉起 VB-Audio 官方安装窗口：请点击其中的 Install Driver，装完关闭该窗口，这里会自动继续。";
            CableSetup.LaunchInstaller(result => Dispatcher.BeginInvoke(() =>
            {
                Close();
                switch (result)
                {
                    case CableInstallResult.Installed:
                        App.Notify("虚拟声卡已安装", "麦克风设备「PhoneLink Mic」已就绪");
                        onInstalled?.Invoke();
                        break;
                    case CableInstallResult.StillMissing:
                        App.Notify("虚拟声卡未安装", "官方窗口未完成安装（被取消或关闭）。可再次开启麦克风重新引导", warning: true);
                        break;
                    case CableInstallResult.CancelledUac:
                        App.Notify("已取消", "未授予管理员权限，虚拟声卡未安装", warning: true);
                        break;
                    case CableInstallResult.ScriptMissing:
                        App.Notify("引导失败", "找不到安装辅助脚本（tools\\vbcable\\install-cable.ps1），安装包可能不完整", warning: true);
                        break;
                }
            }));
        };
    }
}

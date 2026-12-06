using System.Windows.Media;
using Microsoft.Win32;

namespace PhoneLink;

/// <summary>
/// 明暗主题（亮色=纸灰）。实现=替换 Application.Resources 字典条目为新画刷实例：
/// Theme.xaml 里的画刷在 BAML 加载时会被 WPF 冻结，无法原地突变 Color；因此全部
/// 可切换画刷的消费点一律 DynamicResource，换条目即全域生效。
/// 不参与替换：Accent（品牌蓝）、PreviewBg（视频井）、PillBg/PillLine/Viewfinder/Vp*（视频面恒暗）。
/// </summary>
public static class ThemeManager
{
    /// <summary>当前已应用主题（"dark"/"light"）。</summary>
    public static string Current { get; private set; } = "dark";

    /// <summary>主题应用完成（UI 线程触发；窗口用它重刷代码赋色的 chrome 前景）。</summary>
    public static event Action? ThemeApplied;

    /// <summary>"system" 解析 Windows 应用主题；未知值兜底暗色。</summary>
    public static string Resolve(string mode) => mode switch
    {
        "light" => "light",
        "dark" => "dark",
        _ => IsSystemLight() ? "light" : "dark",
    };

    static bool IsSystemLight()
    {
        try
        {
            return Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme", 1) is int v && v == 1;
        }
        catch { return false; }
    }

    public static void Apply(string theme)
    {
        bool light = theme == "light";
        Current = light ? "light" : "dark";
        Set("GroundBrush",            light ? "#F2F3F5" : "#1A1B1E");
        Set("SurfaceBrush",           light ? "#FFFFFF" : "#212227");
        Set("RaisedBrush",            light ? "#F1F2F4" : "#2A2B31");
        Set("RuleBrush",              light ? "#E3E5E9" : "#33353B");
        Set("BorderBrushToken",       light ? "#E3E5E9" : "#33353B");
        Set("ControlBorderBrush",     light ? "#D6D9DF" : "#3A3B40");
        Set("InkBrush",               light ? "#1B1D22" : "#F2F3F5");
        Set("Ink2Brush",              light ? "#5C6068" : "#A9ABB1");
        Set("Ink3Brush",              light ? "#8F939B" : "#7B7D83");
        Set("AccentCardBgBrush",      light ? "#E9F1FB" : "#2D3242");
        Set("AccentCardBorderBrush",  light ? "#BFD6F2" : "#3D557B");
        Set("PositiveBrush",          light ? "#2E8C6B" : "#44A282");
        Set("PositiveInkBrush",       light ? "#1F8B66" : "#5FC39C");
        Set("PositivePillBgBrush",    light ? "#E4F4EC" : "#1B2828");
        Set("WarningBrush",           light ? "#B57F1F" : "#E5A93B");
        ThemeApplied?.Invoke();
    }

    /// <summary>替换画刷条目：写入主字典（优先级高于 merged Theme.xaml），新实例不冻结，
    /// DynamicResource 消费点即时生效。已是目标色（未冻结实例）时跳过。</summary>
    static void Set(string key, string hex)
    {
        var c = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);
        if (App.Current?.TryFindResource(key) is SolidColorBrush cur && !cur.IsFrozen && cur.Color == c) return;
        App.Current!.Resources[key] = new SolidColorBrush(c);
    }
}

using System.IO;

namespace PhoneLink;

/// <summary>极简日志：内存事件 + 追加写文件。带级别前缀，UI 日志页按前缀过滤。
/// 文件在 %AppData%\PhoneLink\（与 config.json 同处），换机安装零配置。</summary>
public static class Log
{
    static readonly object Lock = new();
    static int _writes;
    public static event Action<string>? OnEntry;
    static readonly string LogFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "PhoneLink", "phonelink.log");

    public static void Info(string msg) => Write("", msg);
    public static void Warn(string msg) => Write(" [警告]", msg);
    public static void Error(string msg) => Write(" [错误]", msg);

    static void Write(string tag, string msg)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff}{tag} {msg}";
        lock (Lock)
        {
            try
            {
                // 简易轮转：超 5MB 归档为 .old（日志不无限增长）
                if (++_writes % 512 == 0)
                {
                    var info = new FileInfo(LogFilePath);
                    if (info.Exists && info.Length > 5_000_000) File.Move(LogFilePath, LogFilePath + ".old", overwrite: true);
                }
                File.AppendAllText(LogFilePath, line + Environment.NewLine);
            }
            catch { }
        }
        // 订阅者（UI/通知）异常不得反噬日志调用方所在线程
        try { OnEntry?.Invoke(line); } catch { }
    }
}

using System.Globalization;
using System.IO;
using System.Text;

namespace MultiCopy.Services;

/// <summary>
/// 极简文件日志：%APPDATA%\MultiCopy\logs\app-yyyyMMdd.log，按天一个文件，保留 14 天。
///
/// 定位：只记"出了问题要回头看"的事件——未处理异常、数据损坏 / 保存失败、钩子失效、启动与退出。
/// 高频调试信息仍走 Debug.WriteLine（Release 下不输出），避免日志变成剪贴板活动的流水账。
/// 隐私约定：<b>绝不写入剪贴板内容或片段内容</b>，只写事件名、异常与文件路径。
/// 任何线程可调用；日志自身的失败一律吞掉——日志不能成为新的崩溃源。
/// </summary>
internal static class AppLog
{
    private const int RetentionDays = 14;
    private const string FilePrefix = "app-";
    private static readonly object Gate = new();
    private static bool _retentionSwept;

    public static void Info(string message) => Write("INFO ", message, null);
    public static void Warn(string message) => Write("WARN ", message, null);
    public static void Warn(string message, Exception ex) => Write("WARN ", message, ex);
    public static void Error(string message) => Write("ERROR", message, null);
    public static void Error(string message, Exception? ex) => Write("ERROR", message, ex);

    /// <summary>当前日志文件路径（给"详情见日志"之类的提示用）。</summary>
    public static string CurrentFile => Path.Combine(AppPaths.LogsDir, $"{FilePrefix}{DateTime.Now:yyyyMMdd}.log");

    private static void Write(string level, string message, Exception? ex)
    {
        try
        {
            var sb = new StringBuilder(256);
            sb.Append(DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture))
              .Append(' ').Append(level)
              .Append(" [T").Append(Environment.CurrentManagedThreadId).Append("] ")
              .Append(message.TrimEnd()).AppendLine();
            if (ex != null) sb.Append(ex).AppendLine();
            string text = StripControlChars(sb.ToString());

            lock (Gate)
            {
                Directory.CreateDirectory(AppPaths.LogsDir);
                File.AppendAllText(CurrentFile, text, Encoding.UTF8);
                if (!_retentionSwept)
                {
                    // 每个进程清一次旧日志即可（常驻进程跨天时最多多留一天）
                    _retentionSwept = true;
                    SweepOldLogs(AppPaths.LogsDir);
                }
            }
        }
        catch
        {
            // 日志失败一律吞掉：磁盘满、目录无权限等都不该反过来拖垮程序
        }
    }

    /// <summary>去掉换行 / 制表以外的控制字符，避免日志文件被不可见字符污染。</summary>
    internal static string StripControlChars(string text)
    {
        bool dirty = false;
        foreach (char c in text)
        {
            if (c < 0x20 && c != '\r' && c != '\n' && c != '\t') { dirty = true; break; }
        }
        if (!dirty) return text;

        var chars = text.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            char c = chars[i];
            if (c < 0x20 && c != '\r' && c != '\n' && c != '\t') chars[i] = ' ';
        }
        return new string(chars);
    }

    /// <summary>按文件名里的日期删除过期日志；文件名不合规的一律不动。</summary>
    internal static bool IsExpiredLogFileName(string fileName, DateTime today)
    {
        string name = Path.GetFileNameWithoutExtension(fileName);
        if (name.Length != FilePrefix.Length + 8 || !name.StartsWith(FilePrefix, StringComparison.Ordinal))
            return false;
        return DateTime.TryParseExact(name.AsSpan(FilePrefix.Length), "yyyyMMdd",
                   CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime date)
               && date < today.AddDays(-RetentionDays);
    }

    /// <summary>删除目录里的过期日志；删不掉的留着下次再清。</summary>
    internal static void SweepOldLogs(string dir)
    {
        foreach (var file in Directory.EnumerateFiles(dir, FilePrefix + "*.log"))
        {
            if (!IsExpiredLogFileName(Path.GetFileName(file), DateTime.Today)) continue;
            try { File.Delete(file); } catch { /* 删不掉就留着，下次再清 */ }
        }
    }
}

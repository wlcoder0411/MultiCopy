using System.IO;
using System.Text.Json;

namespace MultiCopy.Services;

/// <summary>单个候选文件的读取结果。</summary>
internal enum ReadOutcome
{
    /// <summary>读取并反序列化成功。</summary>
    Ok,
    /// <summary>读到了内容但解释不了（不是合法 JSON、条目缺少类型判别符等）—— 真正的损坏，可以隔离。</summary>
    Corrupt,
    /// <summary>读不出来（被占用、权限不足、IO 错误）—— 瞬时问题，绝不能当成损坏。</summary>
    Unreadable,
}

/// <summary>
/// JSON 文件读写的统一入口：原子写入 + 损坏隔离 + 中断残留恢复。
///
/// 为什么需要它（历史教训）：
/// - 早先四个存储服务各自实现「读失败就 File.Delete 原文件」，文件一旦损坏，用户数据
///   被静默清空且无从找回。
/// - <see cref="File.Replace"/> 在替换过程中被中断（进程被强杀、断电）时，Windows 会在
///   目标同目录留下 <c>&lt;目标&gt;~RF&lt;随机&gt;.TMP</c> 备份。本机实测残留过 3 个，
///   其中一个含完整的用户置顶内容，而主文件已被写空——这份数据此前没有任何恢复路径。
///
/// 候选优先级（新的在前）：
/// 1. <c>&lt;目标&gt;.tmp</c> —— 本服务被中断的保存。写完 .tmp 才会去替换主文件，
///    所以它一旦存活就一定**比主文件新**，且只可能是完整的或半截的（半截会被判损坏）。
/// 2. 主文件本身。
/// 3. <c>&lt;目标&gt;~RF*.TMP</c> —— File.Replace 替换下来的**旧**内容，按时间从新到旧。
///
/// 铁律：
/// - 只有「读到了内容但解释不了」（不是合法 JSON、条目缺少类型判别符等）才隔离（改名为 <c>.corrupt-时间戳</c>），**绝不删除**。
/// - 读不出来（占用 / 权限 / IO 错误）一律原样保留、不隔离、不删除，留给下次启动重试——
///   把瞬时 IO 失败当成损坏，会让用户配置在一次卡顿后被整体回落成默认值。
/// - 只有在已经采纳了某个可用文件之后，才清理其余残留；采纳失败的那个文件必须保留。
/// </summary>
internal static class JsonFileStore
{
    /// <summary>
    /// 本进程内是否发生过损坏隔离。
    /// 供调用方决定是否跳过破坏性动作：例如被隔离的分组索引里引用的图片已不在内存中，
    /// 此时做孤儿清理会把「留待人工抢救」的那份数据的图片删掉。
    /// </summary>
    public static bool AnyQuarantined { get; private set; }

    /// <summary>原子写入：先写 .tmp，再 File.Replace / File.Move 覆盖目标。返回是否成功。</summary>
    public static bool Save<T>(string path, T value, JsonSerializerOptions options)
    {
        byte[] utf8;
        try
        {
            utf8 = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, options));
        }
        catch (Exception ex)
        {
            // 保持原有契约：序列化失败与 IO 失败一样记日志并返回 false，不向 UI 调用方抛异常
            AppLog.Error($"序列化失败 {Path.GetFileName(path)}", ex);
            return false;
        }
        return WriteAllBytesAtomic(path, utf8);
    }

    /// <summary>
    /// 已序列化为 UTF-8 字节的 JSON 原子落盘：供「同一内容同时写主文件与备份」场景复用一份序列化结果，
    /// 避免为两个路径各做一次全量序列化。
    /// </summary>
    public static bool SaveUtf8Bytes(string path, byte[] utf8) => WriteAllBytesAtomic(path, utf8);

    private static bool WriteAllBytesAtomic(string path, byte[] utf8)
    {
        string tempPath = path + ".tmp";
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            // File.WriteAllBytes 与 File.WriteAllText 默认一致：UTF-8 无 BOM
            File.WriteAllBytes(tempPath, utf8);
            if (File.Exists(path)) File.Replace(tempPath, path, null);
            else File.Move(tempPath, path);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Error($"写入失败 {Path.GetFileName(path)}", ex);
            // 写入失败时别留下半截 .tmp，免得下次启动把它当成「更新的完整内容」
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* 忽略 */ }
            return false;
        }
    }

    /// <summary>
    /// 按候选优先级读取并反序列化。返回 false 表示没有可用数据，
    /// 此时 <paramref name="value"/> 为 default，调用方应按空数据继续。
    /// <paramref name="rawJson"/> 返回实际采用的原始文本（供调用方做旧版字段迁移）。
    /// </summary>
    public static bool TryLoad<T>(string path, JsonSerializerOptions options, out T? value, out string? rawJson)
    {
        value = default;
        rawJson = null;

        var unreadable = new List<string>();
        foreach (var candidate in EnumerateCandidates(path))
        {
            switch (TryRead(candidate, options, out value, out rawJson))
            {
                case ReadOutcome.Ok:
                    bool adopted = AdoptAsMain(path, candidate);
                    // 采纳失败的那个文件必须留着（它是目前唯一可用的数据）
                    if (!adopted) unreadable.Add(candidate);
                    DeleteLeftovers(path, keep: unreadable);
                    return true;

                case ReadOutcome.Corrupt:
                    Quarantine(candidate);
                    break;

                default: // Unreadable
                    unreadable.Add(candidate);
                    break;
            }
        }

        value = default;
        rawJson = null;
        return false;
    }

    /// <summary>单个文件读取：区分「损坏」与「读不出来」。</summary>
    private static ReadOutcome TryRead<T>(string path, JsonSerializerOptions options, out T? value, out string? rawJson)
    {
        value = default;
        rawJson = null;

        string json;
        try
        {
            json = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn($"暂时读不出 {Path.GetFileName(path)}，原样保留待下次重试", ex);
            return ReadOutcome.Unreadable;
        }

        if (string.IsNullOrWhiteSpace(json)) return ReadOutcome.Corrupt;

        try
        {
            value = JsonSerializer.Deserialize<T>(json, options);
            if (value == null) return ReadOutcome.Corrupt;
            rawJson = json;
            return ReadOutcome.Ok;
        }
        // 这里不能只接 JsonException。「读到了内容，但解释不了」就是损坏，而解释失败的原因不止语法错误：
        // 多态类型（[JsonPolymorphic]，即带 type 判别符的条目）缺少判别符、判别符被破坏，
        // 或者判别符不在对象首位时，System.Text.Json 抛的是 NotSupportedException。
        // 只认 JsonException 的话，这类损坏会一路抛到 OnStartup：程序启动即崩，而文件没有被隔离，
        // 下一次启动读到同一个文件照样崩——比数据损坏本身严重得多（用户只能手动删文件才能打开程序）。
        // 实测 59 种损坏形态里，有 9 种走的是这条路。
        // DTO 都是简单的数据类、也没有自定义转换器，所以反序列化抛出的异常只会来自内容本身。
        // 仍然排除 OutOfMemoryException：那是进程资源问题，不是这份文件坏了，隔离它无济于事。
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 只记异常类型与消息、不带堆栈：损坏是预期内的数据问题，堆栈没有诊断价值。
            // System.Text.Json 的消息里只有位置与属性名，不含条目内容
            AppLog.Warn($"内容损坏 {Path.GetFileName(path)}（{ex.GetType().Name}: {ex.Message}）");
            value = default;
            rawJson = null;
            return ReadOutcome.Corrupt;
        }
    }

    /// <summary>
    /// 把采纳的候选扶正为主文件。返回是否成功；
    /// 失败时调用方必须保留该候选（它可能是目前唯一可用的数据）。
    /// </summary>
    private static bool AdoptAsMain(string path, string adopted)
    {
        if (string.Equals(adopted, path, StringComparison.OrdinalIgnoreCase)) return true;
        try
        {
            File.Move(adopted, path, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Error($"扶正失败，已保留 {Path.GetFileName(adopted)}", ex);
            return false;
        }
    }

    /// <summary>候选文件按「新 → 旧」排列：自身 .tmp → 主文件 → File.Replace 备份。</summary>
    private static IEnumerable<string> EnumerateCandidates(string path)
    {
        string ownTmp = path + ".tmp";
        if (File.Exists(ownTmp)) yield return ownTmp;
        if (File.Exists(path)) yield return path;

        string? dir = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) yield break;

        List<string> backups;
        try
        {
            backups = Directory.EnumerateFiles(dir, Path.GetFileName(path) + "~RF*.TMP").ToList();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"枚举残留备份失败: {ex.Message}");
            yield break;
        }

        // 时间排序失败（文件在枚举后被删）不应让整个恢复流程失败：退化为枚举顺序
        IEnumerable<string> ordered = backups;
        try
        {
            ordered = backups.OrderByDescending(File.GetLastWriteTimeUtc).ToList();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"备份排序失败，按枚举顺序: {ex.Message}");
        }

        foreach (var f in ordered) yield return f;
    }

    /// <summary>清理残留：保留主文件与 keep 集合中的文件（读不出来的、扶正失败的）。</summary>
    private static void DeleteLeftovers(string path, IReadOnlyCollection<string> keep)
    {
        try
        {
            foreach (var f in EnumerateCandidates(path).ToList())
            {
                if (string.Equals(f, path, StringComparison.OrdinalIgnoreCase)) continue;
                if (keep.Contains(f, StringComparer.OrdinalIgnoreCase)) continue;
                try { File.Delete(f); } catch { /* 单个文件删除失败不影响主流程 */ }
            }
        }
        catch
        {
            // 忽略：残留文件不影响正确性，只是占空间
        }
    }

    /// <summary>把损坏文件改名保留，绝不删除——用户数据宁可留垃圾也不能静默消失。</summary>
    private static void Quarantine(string path)
    {
        AnyQuarantined = true;
        try
        {
            string target = path + ".corrupt-" + DateTime.Now.ToString("yyyyMMddHHmmss");
            File.Move(path, target, overwrite: true);
            // 用户数据出了问题是必须留痕的事件：隔离意味着这次启动丢了一批置顶 / 分组，要能回头查
            AppLog.Warn($"已隔离损坏文件 → {Path.GetFileName(target)}（原文件保留，未删除）");
        }
        catch (Exception ex)
        {
            AppLog.Error($"隔离损坏文件失败 {Path.GetFileName(path)}: {ex.Message}");
        }
    }
}

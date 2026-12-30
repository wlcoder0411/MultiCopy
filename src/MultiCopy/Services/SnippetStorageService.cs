using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MultiCopy.Models;

namespace MultiCopy.Services;

/// <summary>
/// 片段库持久化服务：List&lt;Snippet&gt; 存储到 %APPDATA%\MultiCopy\snippets.json。
/// 容错与原子写入交给 <see cref="JsonFileStore"/>：文件不存在→空列表；损坏→原文件隔离保留
/// （绝不删除）并返回空列表；保存用 .tmp + File.Replace 原子替换。
///
/// 存储安全：片段正文与备注名用 Windows DPAPI（DataProtectionScope.CurrentUser）分别加密落盘
/// （对应 contentEnc / nameEnc，格式 "v1:" + Base64，字段间使用不同附加熵防止密文互换）。
/// 明文 content / name 绝不写出。只有「同一台电脑 + 同一个 Windows 登录账户」能解密。
/// 内存中的 <see cref="Snippet"/> 仍是明文（供显示、搜索与原样粘贴使用）。
///
/// 兼容与韧性：
/// - 读到旧版明文（或回滚到旧版程序后产生的明文）时，与纯密文备份 <c>snippets.json.v2bak</c> 按 Id
///   合并（主文件同 Id 可解项优先），再原子重写主文件为加密格式——避免旧版“读不懂新格式 → 显示空库
///   → 一新增就全量覆盖抹掉密文库”的数据丢失。
/// - 单条密文解不开时只跳过展示、记日志，并把仅含密文字段的原 DTO 保留在后续每次 Save 里写回。
/// - 加密失败绝不退化为明文写盘，磁盘原文件保持不变。
/// </summary>
public static class SnippetStorageService
{
    private static string FilePath => AppPaths.SnippetsFile;
    private static string BackupFilePath => FilePath + ".v2bak";

    private const string EncPrefix = "v1:";
    private static readonly byte[] ContentEntropy = Encoding.UTF8.GetBytes("MultiCopy.Snippets.Dpapi.Content.v1");
    private static readonly byte[] NameEntropy = Encoding.UTF8.GetBytes("MultiCopy.Snippets.Dpapi.Name.v1");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        // 紧凑 JSON：片段库每次保存写主文件+备份两份，紧凑格式显著减少序列化与磁盘写入量
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>上次 Load 中无法解密的密文条目（已剥光明文残余字段）：原样写回防丢。</summary>
    private static List<SnippetDto> _unreadableDtos = new();
    private static string? _unreadableDir;

    /// <summary>加载片段库。文件不存在返回空列表；旧明文或外部明文覆盖自动迁移合并为加密格式。</summary>
    public static List<Snippet> Load()
    {
        _unreadableDtos = new List<SnippetDto>();
        _unreadableDir = AppPaths.DataDir;

        if (!JsonFileStore.TryLoad(FilePath, JsonOptions, out List<SnippetDto>? dtos, out _) || dtos == null)
            return new List<Snippet>();

        var merged = new List<Snippet>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        bool foundPlaintext = MapDtos(dtos, merged, seenIds, allowPreserveUnreadable: true);

        if (foundPlaintext)
        {
            // 密文备份只合并“主文件未成功加载出的同 Id 条目”，不解密的坏记录不覆盖备份好副本
            if (JsonFileStore.TryLoad(BackupFilePath, JsonOptions, out List<SnippetDto>? backupDtos, out _) && backupDtos != null)
                MapDtos(backupDtos, merged, seenIds, allowPreserveUnreadable: false);

            // 若主文件不在位（AdoptAsMain 扶正失败的极罕见情况），不动候选副本，等下次启动重试
            if (File.Exists(FilePath))
                Save(merged);
        }

        return merged;
    }

    /// <summary>把 DTO 解析进 target（按 Id 去重，先出现且可成功解密的优先）。返回是否见过明文字段。</summary>
    private static bool MapDtos(List<SnippetDto> dtos, List<Snippet> target, HashSet<string> seenIds, bool allowPreserveUnreadable)
    {
        bool foundPlaintext = false;
        foreach (var dto in dtos)
        {
            if (dto == null) continue;
            if (dto.Name != null || dto.Content != null) foundPlaintext = true;

            string id = string.IsNullOrEmpty(dto.Id) ? Guid.NewGuid().ToString("N") : dto.Id;
            if (seenIds.Contains(id)) continue;

            try
            {
                string content = dto.ContentEnc != null
                    ? DecryptString(dto.ContentEnc, ContentEntropy)
                    : dto.Content ?? string.Empty;
                string name = dto.NameEnc != null
                    ? DecryptString(dto.NameEnc, NameEntropy)
                    : dto.Name ?? string.Empty;

                if (string.IsNullOrEmpty(content)) continue;

                var item = new Snippet
                {
                    Id = id,
                    Name = name,
                    Content = content,
                    IsSecret = dto.IsSecret,
                    CreatedAt = dto.CreatedAt == default ? DateTime.Now : dto.CreatedAt,
                    LastUsedAt = dto.LastUsedAt,
                };
                // 磁盘上本来就是密文：直接预填缓存，下次保存（哪怕只是 MarkUsed）无需重算 DPAPI
                if (dto.NameEnc != null) { item.NameCipherSource = item.Name; item.NameCipherCache = dto.NameEnc; }
                if (dto.ContentEnc != null) { item.ContentCipherSource = item.Content; item.ContentCipherCache = dto.ContentEnc; }
                target.Add(item);
                seenIds.Add(id);
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException)
            {
                // 只记 Id 与异常类型，不记片段任何明文/密文内容
                AppLog.Warn($"片段解密失败，已保留密文暂不展示（id={dto.Id}, {ex.GetType().Name}）");
                if (allowPreserveUnreadable)
                {
                    // 重建干净 DTO：只带密文字段，杜绝把混杂的明文 Name/Content 原样写回磁盘
                    _unreadableDtos.Add(new SnippetDto
                    {
                        Id = dto.Id,
                        NameEnc = dto.NameEnc,
                        ContentEnc = dto.ContentEnc,
                        IsSecret = dto.IsSecret,
                        CreatedAt = dto.CreatedAt,
                        LastUsedAt = dto.LastUsedAt,
                    });
                }
            }
        }
        return foundPlaintext;
    }

    /// <summary>保存片段库（加密后原子写主文件，成功后同步写一份纯密文备份）。加密失败不写盘。</summary>
    public static bool Save(IReadOnlyList<Snippet> snippets)
    {
        try
        {
            var dtos = new List<SnippetDto>(snippets.Count + _unreadableDtos.Count);
            foreach (var s in snippets)
            {
                string nameCipher;
                if (s.NameCipherCache != null && ReferenceEquals(s.Name, s.NameCipherSource))
                {
                    nameCipher = s.NameCipherCache;
                }
                else
                {
                    nameCipher = EncryptString(s.Name ?? string.Empty, NameEntropy);
                    s.NameCipherSource = s.Name;
                    s.NameCipherCache = nameCipher;
                }

                string contentCipher;
                if (s.ContentCipherCache != null && ReferenceEquals(s.Content, s.ContentCipherSource))
                {
                    contentCipher = s.ContentCipherCache;
                }
                else
                {
                    contentCipher = EncryptString(s.Content ?? string.Empty, ContentEntropy);
                    s.ContentCipherSource = s.Content;
                    s.ContentCipherCache = contentCipher;
                }

                dtos.Add(new SnippetDto
                {
                    Id = string.IsNullOrEmpty(s.Id) ? Guid.NewGuid().ToString("N") : s.Id,
                    NameEnc = nameCipher,
                    ContentEnc = contentCipher,
                    IsSecret = s.IsSecret,
                    CreatedAt = s.CreatedAt,
                    LastUsedAt = s.LastUsedAt,
                });
            }

            if (string.Equals(_unreadableDir, AppPaths.DataDir, StringComparison.OrdinalIgnoreCase))
                dtos.AddRange(_unreadableDtos);

            // 只序列化一次，同一份密文 JSON 字节原子写入主文件与备份；任何加密失败都在写盘前抛出并中止
            byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(dtos, JsonOptions);
            if (!JsonFileStore.SaveUtf8Bytes(FilePath, utf8))
                return false;

            // 备份同样只含密文；写失败不影响主文件已保存的事实，只由 JsonFileStore 记日志
            JsonFileStore.SaveUtf8Bytes(BackupFilePath, utf8);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Error("片段加密保存失败（本次改动未落盘，磁盘原文件保持不变）", ex);
            return false;
        }
    }

    private static string EncryptString(string plain, byte[] entropy)
    {
        byte[] plainBytes = Encoding.UTF8.GetBytes(plain);
        try
        {
            byte[] cipher = ProtectedData.Protect(plainBytes, entropy, DataProtectionScope.CurrentUser);
            return EncPrefix + Convert.ToBase64String(cipher);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    private static string DecryptString(string encoded, byte[] entropy)
    {
        if (!encoded.StartsWith(EncPrefix, StringComparison.Ordinal))
            throw new FormatException("未知的片段密文版本前缀");
        byte[] cipher = Convert.FromBase64String(encoded.Substring(EncPrefix.Length));
        byte[] plain = ProtectedData.Unprotect(cipher, entropy, DataProtectionScope.CurrentUser);
        try
        {
            return Encoding.UTF8.GetString(plain);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>磁盘 DTO：与内存模型分离，确保明文 Content/Name 绝不会被序列化器写进 JSON。</summary>
    private sealed class SnippetDto
    {
        public string Id { get; set; } = "";

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Name { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? NameEnc { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Content { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ContentEnc { get; set; }

        public bool IsSecret { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? LastUsedAt { get; set; }
    }
}

using System.IO;
using System.Text.Json;
using MultiCopy.Models;
using MultiCopy.Services;
using Xunit;

namespace MultiCopy.Tests;

/// <summary>
/// 片段库 DPAPI 加密落盘测试：数据目录指向一次性临时目录，不碰真实 %APPDATA%\MultiCopy。
/// 使用虚构测试密钥（绝不把真实密码写进测试）。
/// </summary>
public sealed class SnippetEncryptionTests : IDisposable
{
    private readonly TempDataDir _temp = new();

    public void Dispose() => _temp.Dispose();

    private string SnippetFile => _temp.File("snippets.json");

    [Fact]
    public void Save_WritesEncryptedFields_NoPlaintextOnDisk_AndRoundTrips()
    {
        const string phone = "13800001234";
        const string password = "FakePass_9x7Q!";
        const string secretRemark = "银行卡支付密码";

        var lib = new SnippetLibrary(new List<Snippet>());
        var s1 = lib.Add(secretRemark, phone, isSecret: true);
        lib.Add("普通备注", "普通语句", isSecret: false);
        lib.MarkUsed(s1.Id);

        string raw = File.ReadAllText(SnippetFile);
        Assert.DoesNotContain(phone, raw);
        Assert.DoesNotContain(password, raw);
        Assert.DoesNotContain(secretRemark, raw);
        Assert.DoesNotContain("\"content\":", raw, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("contentEnc", raw, StringComparison.Ordinal);

        var loaded = SnippetStorageService.Load();
        Assert.Equal(2, loaded.Count);
        var reloaded = loaded.Single(s => s.IsSecret);
        Assert.Equal(phone, reloaded.Content);
        Assert.Equal(secretRemark, reloaded.Name);
        Assert.Equal(s1.Id, reloaded.Id);
        Assert.NotNull(reloaded.LastUsedAt);

        // MarkUsed 后二次保存仍是密文
        Assert.DoesNotContain(phone, File.ReadAllText(SnippetFile));
    }

    [Fact]
    public void LegacyPlaintextFile_IsReadAndMigratedToEncryptedImmediately()
    {
        const string legacyPhone = "13912345678";
        string legacyJson = JsonSerializer.Serialize(new[]
        {
            new
            {
                id = "legacy1",
                name = "旧手机号",
                content = legacyPhone,
                isSecret = false,
                createdAt = new DateTime(2026, 1, 1, 8, 0, 0),
                lastUsedAt = (DateTime?)null,
            }
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        File.WriteAllText(SnippetFile, legacyJson);

        var loaded = SnippetStorageService.Load();

        var item = Assert.Single(loaded);
        Assert.Equal(legacyPhone, item.Content);
        Assert.Equal("旧手机号", item.Name);
        Assert.Equal("legacy1", item.Id);

        // 首次读取后磁盘立即被改写为密文，明文备注名与正文都不再出现
        string migratedRaw = File.ReadAllText(SnippetFile);
        Assert.DoesNotContain(legacyPhone, migratedRaw);
        Assert.DoesNotContain("旧手机号", migratedRaw);
        Assert.Contains("contentEnc", migratedRaw);
        Assert.Contains("nameEnc", migratedRaw);
    }

    [Fact]
    public void UndecryptableCiphertext_IsSkippedFromUi_ButPreservedOnDisk()
    {
        const string goodSecret = "GoodSecretValue_123";
        var lib = new SnippetLibrary(new List<Snippet>());
        lib.Add("好的", goodSecret, isSecret: true);

        // 人为加入一条“别的账户加密/密文损坏”的记录（有效的 v1: 前缀 + 非 DPAPI 密文字节）
        var doc = JsonDocument.Parse(File.ReadAllText(SnippetFile));
        var list = JsonSerializer.Deserialize<List<Dictionary<string, JsonElement>>>(doc.RootElement.GetRawText())!;
        list.Add(new Dictionary<string, JsonElement>
        {
            ["id"] = JsonSerializer.SerializeToElement("foreign1"),
            ["contentEnc"] = JsonSerializer.SerializeToElement("v1:AAAAAAAABBBBBBBBCCCCCCCC"),
            ["isSecret"] = JsonSerializer.SerializeToElement(true),
            ["createdAt"] = JsonSerializer.SerializeToElement("2026-01-01T00:00:00"),
        });
        File.WriteAllText(SnippetFile, JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true }));

        var loaded = SnippetStorageService.Load();
        // 好条目正常解密返回，坏密文不抛异常也不进列表
        Assert.Single(loaded);
        Assert.Equal(goodSecret, loaded[0].Content);

        // 后续对正常条目的增删改保存，不得把解不开的密文从磁盘抹掉
        loaded[0].Content = goodSecret + "_updated";
        SnippetStorageService.Save(loaded);

        string rawAfter = File.ReadAllText(SnippetFile);
        Assert.Contains("foreign1", rawAfter);
        Assert.Contains("v1:AAAAAAAABBBBBBBBCCCCCCCC", rawAfter);

        // 下一次 Load 依然只展示能解开的记录，不崩
        var loaded2 = SnippetStorageService.Load();
        Assert.Single(loaded2);
        Assert.Equal(goodSecret + "_updated", loaded2[0].Content);
    }

    [Fact]
    public void UnreadableItems_AreNotCarriedAcrossDifferentDataDirs()
    {
        // 在目录 A 制造一条解不开的密文并 Load（填充 _unreadableDtos）
        File.WriteAllText(SnippetFile, "[{\"id\":\"u1\",\"contentEnc\":\"v1:AAAAAAAABBBBBBBB\"}]");
        Assert.Empty(SnippetStorageService.Load());

        // 切到全新的目录 B（不先调 Load，直接 Save）——不应把目录 A 的未解密记录写进来
        using var tempB = new TempDataDir();
        SnippetStorageService.Save(new List<Snippet> { new() { Name = "B", Content = "onlyB", IsSecret = false } });
        string rawB = File.ReadAllText(tempB.File("snippets.json"));
        // 反序列化检查 id 字段而非裸子串（短字符串可能随机出现在 Base64 密文中）
        using var doc = JsonDocument.Parse(rawB);
        var ids = doc.RootElement.EnumerateArray()
            .Select(e => e.GetProperty("id").GetString())
            .ToList();
        Assert.DoesNotContain("u1", ids);
        Assert.Single(SnippetStorageService.Load());
    }

    [Fact]
    public void MixedPlaintextAndBrokenCiphertext_StripsPlaintextOnRewrite()
    {
        const string badEnc = "v1:AAAAAAAABBBBBBBB";
        string raw = $"[{{\"id\":\"m1\",\"name\":\"残留明文备注\",\"contentEnc\":\"{badEnc}\",\"content\":\"残留明文正文\",\"isSecret\":true}}]";
        File.WriteAllText(SnippetFile, raw);

        Assert.Empty(SnippetStorageService.Load());
        // 显式 Save 触发写回
        SnippetStorageService.Save(new List<Snippet>());

        string after = File.ReadAllText(SnippetFile);
        Assert.DoesNotContain("残留明文备注", after);
        Assert.DoesNotContain("残留明文正文", after);
        Assert.Contains(badEnc, after);
    }

    [Fact]
    public void OldVersionOverwritesEncryptedFile_BackupRestoresAndMergesById()
    {
        // 1. 先保存两条加密片段（同步生成密文备份）
        var lib = new SnippetLibrary(new List<Snippet>());
        var a = lib.Add("密码A", "SecretA_123", isSecret: true);
        var b = lib.Add("常用B", "HelloB", isSecret: false);

        // 2. 模拟旧版程序覆盖了主文件：旧版只留下 1 条新加的明文项（原两条密文在旧版里显示为空后被覆盖）
        string legacyOverwrite = JsonSerializer.Serialize(new[]
        {
            new { id = "newInOld", name = "旧版新加", content = "PlainFromOld", isSecret = false, createdAt = DateTime.Now, lastUsedAt = (DateTime?)null }
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        File.WriteAllText(SnippetFile, legacyOverwrite);

        // 3. 新版再次启动：应从备份恢复 A、B，并保留旧版新增的 PlainFromOld，合并后落盘全为密文
        var loaded = SnippetStorageService.Load();
        Assert.Equal(3, loaded.Count);
        Assert.Contains(loaded, s => s.Id == a.Id && s.Content == "SecretA_123" && s.IsSecret);
        Assert.Contains(loaded, s => s.Id == b.Id && s.Content == "HelloB");
        Assert.Contains(loaded, s => s.Id == "newInOld" && s.Content == "PlainFromOld");

        string rawMain = File.ReadAllText(SnippetFile);
        Assert.DoesNotContain("SecretA_123", rawMain);
        Assert.DoesNotContain("PlainFromOld", rawMain);
        Assert.DoesNotContain("SecretA_123", File.ReadAllText(SnippetFile + ".v2bak"));
    }

    [Fact]
    public void RepeatedLoad_OnAlreadyEncryptedFile_DoesNotRewriteDisk()
    {
        SnippetStorageService.Save(new List<Snippet> { new() { Name = "n", Content = "c", IsSecret = false } });
        string before = File.ReadAllText(SnippetFile);
        var first = SnippetStorageService.Load();
        string after = File.ReadAllText(SnippetFile);

        Assert.Single(first);
        Assert.Equal(before, after); // 已加密文件二次加载幂等，不反复重写
    }
}

using System.Reflection;
using System.Text.RegularExpressions;
using MessageService.Data.Crypto;
using MessageService.Options;
using MessageService.Web.Tests.TestSupport;

namespace MessageService.Web.Tests.Configuration;

/// <summary>程式讀得到的每個設定鍵，恰好列在 README 的主表或 docs/SETTINGS.md 其中一處。
/// 鍵的清單由程式碼自動收集，新增設定卻沒寫進文件就會失敗。</summary>
public partial class SettingsReferenceDocTests
{
    [Fact]
    public void EverySettingIsDocumentedExactlyOnce()
    {
        var documented = MainTableKeys().Concat(ReferenceKeys()).ToArray();
        var used = OptionsKeys().Concat(KeysReadByName()).ToHashSet();

        Assert.Empty(used.Except(documented));
        Assert.Empty(documented.Except(used));
        Assert.Empty(documented.GroupBy(key => key).Where(group => group.Count() > 1).Select(group => group.Key));
    }

    [Fact]
    public void MainTableListsOnlyTheEighteenKeysToFill()
    {
        Assert.Equal(18, MainTableKeys().Count());
    }

    private static IEnumerable<string> MainTableKeys()
    {
        var readme = RepositoryFiles.ReadAllText("README.md").ReplaceLineEndings("\n");
        var start = readme.IndexOf("\n### 設定\n", StringComparison.Ordinal);
        Assert.True(start >= 0, "README.md 找不到「### 設定」一節。");
        var end = readme.IndexOf("\n#", start + 5, StringComparison.Ordinal);
        return TableKeys(readme[start..end]);
    }

    private static IEnumerable<string> ReferenceKeys() =>
        TableKeys(RepositoryFiles.ReadAllText("docs", "SETTINGS.md"));

    private static IEnumerable<string> TableKeys(string markdown) =>
        TableRow().Matches(markdown).Select(match => match.Groups[1].Value);

    private static IEnumerable<string> OptionsKeys() =>
        from assembly in new[] { typeof(LineOptions).Assembly, typeof(EncryptionOptions).Assembly }
        from type in assembly.GetTypes()
        let section = type.GetField("SectionName", BindingFlags.Public | BindingFlags.Static)?.GetRawConstantValue()
        where section is not null
        from property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
        where property.CanWrite
        select $"{section}:{property.Name}";

    /// <summary>不經 Options、直接用名稱讀的鍵：整個字串就是「區段:名稱」、來源白名單的區段名稱、
    /// 沒有區段的單一鍵，以及連線字串。</summary>
    private static IEnumerable<string> KeysReadByName()
    {
        var separator = Path.DirectorySeparatorChar;
        return Directory.EnumerateFiles(Path.Combine(RepositoryFiles.Root, "MessageService.Web"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{separator}obj{separator}") && !path.Contains($"{separator}bin{separator}"))
            .Select(path => string.Join('\n', File.ReadLines(path).Where(line => !line.TrimStart().StartsWith("//"))))
            .SelectMany(source => SectionedKey().Matches(source).Select(match => match.Groups[1].Value)
                .Concat(SingleKey().Matches(source).Select(match => match.Groups[1].Value))
                .Concat(ConnectionString().Matches(source).Select(match => $"ConnectionStrings:{match.Groups[1].Value}")));
    }

    [GeneratedRegex(@"^\| `([A-Za-z]+(?::[A-Za-z]+)*)` \|", RegexOptions.Multiline)]
    private static partial Regex TableRow();

    [GeneratedRegex(@"""([A-Z][A-Za-z]+(?::[A-Z][A-Za-z]+)+)""")]
    private static partial Regex SectionedKey();

    [GeneratedRegex(@"(?:Configuration\[|Configuration\.GetValue(?:<[^>]+>)?\()""([A-Za-z]+)""")]
    private static partial Regex SingleKey();

    [GeneratedRegex(@"GetConnectionString\(""([A-Za-z]+)""")]
    private static partial Regex ConnectionString();
}

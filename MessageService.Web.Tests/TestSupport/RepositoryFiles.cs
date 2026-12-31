namespace MessageService.Web.Tests.TestSupport;

/// <summary>讀取 repo 裡不參與編譯的檔案（部署樣板、文件、原始碼）。</summary>
internal static class RepositoryFiles
{
    public static string Root { get; } = FindRoot();

    public static string ReadAllText(params string[] relativePath) =>
        File.ReadAllText(Path.Combine([Root, .. relativePath]));

    private static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "deploy"))
                && Directory.Exists(Path.Combine(dir.FullName, "MessageService.Web")))
            {
                return dir.FullName;
            }
        }

        throw new DirectoryNotFoundException($"從 {AppContext.BaseDirectory} 往上找不到 repo 根目錄。");
    }
}

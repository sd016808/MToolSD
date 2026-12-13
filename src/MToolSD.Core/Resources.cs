namespace MToolSD.Core;

/// <summary>內建資源（BepInEx、XUnity、外掛 DLL、字型）的位置。</summary>
public static class Resources
{
    private static readonly Lazy<IReadOnlyList<string>> Roots = new(() =>
    {
        var list = new List<string> { Path.Combine(AppContext.BaseDirectory, "resources") };
        // 開發時：往上找專案根目錄的 resources/
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "resources");
            if (Directory.Exists(Path.Combine(candidate, "bepinex")) && !list.Contains(candidate)) list.Add(candidate);
        }
        return list;
    });

    public static string? Find(string relative)
    {
        foreach (var root in Roots.Value)
        {
            var p = Path.Combine(root, relative);
            if (File.Exists(p) || Directory.Exists(p)) return p;
        }
        return null;
    }

    public static string Require(string relative) =>
        Find(relative) ?? throw new FileNotFoundException("找不到內建資源：" + relative);
}

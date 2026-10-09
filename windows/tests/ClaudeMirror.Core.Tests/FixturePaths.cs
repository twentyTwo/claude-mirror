namespace ClaudeMirror.Core.Tests;

public static class FixturePaths
{
    /// <summary>Walks up from the test assembly to find the repo root containing spec/fixtures.</summary>
    public static string FixturesRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "spec", "fixtures");
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent!;
        }
        throw new InvalidOperationException($"spec/fixtures not found above {AppContext.BaseDirectory}");
    }

    public static string ProjectsRoot() => Path.Combine(FixturesRoot(), "projects");
}

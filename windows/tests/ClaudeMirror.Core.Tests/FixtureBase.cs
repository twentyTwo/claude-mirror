namespace ClaudeMirror.Core.Tests;

public abstract class FixtureBase
{
    protected static string FixtureProjectsRoot => FixturePaths.ProjectsRoot();

    protected static string FixtureClaudeRoot => FixturePaths.FixturesRoot();

    protected static TempDirHandle TempDir() => new(Path.Combine(Path.GetTempPath(), "claudemirror-tests-" + Guid.NewGuid().ToString("N")));

    protected sealed class TempDirHandle : IDisposable
    {
        public string Path { get; }
        public TempDirHandle(string path) { Path = path; System.IO.Directory.CreateDirectory(path); }
        public static implicit operator string(TempDirHandle d) => d.Path;
        public void Dispose()
        {
            try { System.IO.Directory.Delete(Path, recursive: true); } catch (IOException) { }
        }
    }
}

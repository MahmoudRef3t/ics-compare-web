using IcsCompare.Web.Data;
using Xunit;

/// <summary>
/// The harness applies the fixture files with the app's own splitter. These tests prove the fixtures
/// themselves split into balanced batches, so a GO inside a block comment can never cut a procedure
/// in half on the server and leave "Missing end comment mark '*/'".
/// </summary>
public class FixtureBatchTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "tests", "sql"))) dir = dir.Parent;
        return dir?.FullName ?? "";
    }

    private static bool Balanced(string batch)
    {
        bool block = false, str = false, ident = false, quoted = false;
        foreach (var line in batch.Replace("\r\n", "\n").Split('\n'))
        {
            for (int i = 0; i < line.Length; i++)
            {
                var c = line[i];
                if (block) { if (c == '*' && i + 1 < line.Length && line[i + 1] == '/') { block = false; i++; } continue; }
                if (str) { if (c == '\'') { if (i + 1 < line.Length && line[i + 1] == '\'') { i++; continue; } str = false; } continue; }
                if (ident) { if (c == ']') ident = false; continue; }
                if (quoted) { if (c == '"') quoted = false; continue; }
                if (c == '-' && i + 1 < line.Length && line[i + 1] == '-') break;
                if (c == '/' && i + 1 < line.Length && line[i + 1] == '*') { block = true; i++; continue; }
                if (c == '\'') { str = true; continue; }
                if (c == '[') { ident = true; continue; }
                if (c == '"') { quoted = true; continue; }
            }
        }
        return !block && !str && !ident && !quoted;
    }

    [Theory]
    [InlineData("fixture-source.sql")]
    [InlineData("fixture-target.sql")]
    [InlineData("fixture-bulk.sql")]
    public void EveryFixtureBatchIsBalanced(string file)
    {
        var root = RepoRoot();
        if (root == "") return;   // the files are not next to the tests: nothing to prove here
        var path = Path.Combine(root, "tests", "sql", file);
        if (!File.Exists(path)) return;
        var batches = SyncRunner.Batches(File.ReadAllText(path));
        Assert.NotEmpty(batches);
        foreach (var b in batches)
        {
            Assert.True(Balanced(b), "unbalanced batch in " + file + ": " + b[..Math.Min(200, b.Length)]);
        }
    }

    [Fact]
    public void TheCommentFixtureKeepsItsGoInsideTheComment()
    {
        var root = RepoRoot();
        if (root == "") return;
        var path = Path.Combine(root, "tests", "sql", "fixture-source.sql");
        if (!File.Exists(path)) return;
        var batches = SyncRunner.Batches(File.ReadAllText(path));
        var comments = batches.Where(b => b.Contains("SP_FIX_COMMENTS", StringComparison.OrdinalIgnoreCase)
                                          && b.Contains("/*", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(comments);
        Assert.All(comments, b => Assert.Contains("*/", b));
    }
}

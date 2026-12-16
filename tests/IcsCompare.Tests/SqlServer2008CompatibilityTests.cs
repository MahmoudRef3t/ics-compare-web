using System.Text.RegularExpressions;
using Xunit;

/// <summary>
/// The target server this tool is used against is SQL Server 2008 (10.0.1600). A single statement
/// the server does not understand makes the whole tool useless there, and nothing in the unit tests
/// touches a real 2008 instance, so the source itself is checked: no construct newer than 2008 may
/// appear in a catalog query or in a generated statement.
/// </summary>
public class SqlServer2008CompatibilityTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "src", "IcsCompare.Web"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static IEnumerable<(string Path, string Text)> Sources(string folder, string pattern)
    {
        var root = Path.Combine(RepoRoot(), folder);
        foreach (var file in Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories))
        {
            if (file.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar) ||
                file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar) ||
                file.Contains("wwwroot" + Path.DirectorySeparatorChar + "lib")) continue;
            yield return (file, File.ReadAllText(file));
        }
    }

    /// <summary>Each entry: what the construct is, the first version that understands it, and the pattern.</summary>
    private static readonly (string Name, string Since, string Pattern)[] NewerThan2008 =
    {
        ("STRING_AGG", "2017", @"\bSTRING_AGG\s*\("),
        ("CONCAT_WS", "2017", @"\bCONCAT_WS\s*\("),
        ("STRING_SPLIT", "2016", @"\bSTRING_SPLIT\s*\("),
        ("OPENJSON", "2016", @"\bOPENJSON\s*\("),
        ("DROP ... IF EXISTS", "2016", @"\bDROP\s+(TABLE|INDEX|VIEW|PROCEDURE|PROC|FUNCTION|SYNONYM|SEQUENCE|TRIGGER)\s+IF\s+EXISTS\b"),
        ("CREATE OR ALTER", "2016 SP1", @"\bCREATE\s+OR\s+ALTER\b"),
        ("THROW", "2012", @"\bTHROW\b\s*[0-9(]"),
        ("TRY_CAST", "2012", @"\bTRY_CAST\s*\("),
        ("TRY_CONVERT", "2012", @"\bTRY_CONVERT\s*\("),
        ("IIF", "2012", @"\bIIF\s*\("),
        ("CHOOSE", "2012", @"\bCHOOSE\s*\("),
        ("OFFSET/FETCH", "2012", @"\bOFFSET\s+[0-9@]+\s+ROWS\b|\bFETCH\s+NEXT\b"),
        ("CONCAT", "2012", @"\bCONCAT\s*\("),
        ("FORMAT", "2012", @"\bFORMAT\s*\("),
        ("ProductMajorVersion", "2012", @"ProductMajorVersion"),
        ("sys.dm_exec_query_stats", "2008 needs the statement text, not this", @"sys\.dm_exec_query_stats"),
        ("GENERATE_SERIES", "2022", @"\bGENERATE_SERIES\b"),
        ("GREATEST/LEAST", "2022", @"\b(GREATEST|LEAST)\s*\("),
    };

    [Fact]
    public void NoCatalogQueryOrGeneratedStatementUsesAnythingNewerThan2008()
    {
        var offenders = new List<string>();
        foreach (var (path, text) in Sources("src", "*.cs").Concat(Sources("src", "*.js")))
        {
            var lines = text.Split('\n');
            foreach (var (name, since, pattern) in NewerThan2008)
            {
                for (int i = 0; i < lines.Length; i++)
                {
                    if (!Regex.IsMatch(lines[i], pattern, RegexOptions.IgnoreCase)) continue;
                    // a comment may name the construct it is avoiding; only real code counts
                    var trimmed = lines[i].TrimStart();
                    if (trimmed.StartsWith("//") || trimmed.StartsWith("///") || trimmed.StartsWith("*")) continue;
                    offenders.Add(Path.GetFileName(path) + ":" + (i + 1) + " uses " + name + " (" + since + "): " + trimmed.Trim());
                }
            }
        }
        Assert.True(offenders.Count == 0, "constructs newer than SQL Server 2008:\n" + string.Join("\n", offenders));
    }

    [Fact]
    public void SysSequencesIsOnlyReadBehindAVersionGate()
    {
        foreach (var (path, text) in Sources("src", "*.cs"))
        {
            if (!text.Contains("sys.sequences", StringComparison.OrdinalIgnoreCase)) continue;
            Assert.Contains("majorVersion < 11", text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("snapshot.MajorVersion >= 11", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void TheDatabaseListAlwaysExcludesTheSystemDatabases()
    {
        var probe = File.ReadAllText(Path.Combine(RepoRoot(), "src", "IcsCompare.Web", "Data", "ServerProbe.cs"));
        Assert.Contains("database_id > 4", probe);
        foreach (var name in new[] { "master", "model", "msdb", "tempdb" })
            Assert.Contains("'" + name + "'", probe);
        Assert.DoesNotContain("includeSystem", probe, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Reading a module that touches an indexed view, a computed-column index or a filtered index fails
/// unless the session carries the SET options it was created under. Every connection must therefore
/// go through SqlSession, which sets them before anything is read.
/// </summary>
public class SessionOptionsTests
{
    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "src", "IcsCompare.Web"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    [Fact]
    public void EveryConnectionOpensThroughTheSessionHelper()
    {
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Root(), "src"), "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar) ||
                file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)) continue;
            if (Path.GetFileName(file) == "SqlSession.cs") continue;
            var text = File.ReadAllText(file);
            if (text.Contains("new SqlConnection(")) offenders.Add(Path.GetFileName(file));
        }
        Assert.True(offenders.Count == 0,
            "these files open a connection without the required session options: " + string.Join(", ", offenders));
    }

    [Fact]
    public void TheRequiredSessionOptionsAreAllSet()
    {
        var text = File.ReadAllText(Path.Combine(Root(), "src", "IcsCompare.Web", "Data", "SqlSession.cs"));
        foreach (var option in new[]
        {
            "SET ARITHABORT ON", "SET ANSI_NULLS ON", "SET ANSI_WARNINGS ON", "SET ANSI_PADDING ON",
            "SET QUOTED_IDENTIFIER ON", "SET CONCAT_NULL_YIELDS_NULL ON", "SET NUMERIC_ROUNDABORT OFF"
        })
            Assert.Contains(option, text);
    }
}

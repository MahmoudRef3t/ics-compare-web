using System.Diagnostics;
using System.Text;
using System.Text.Json;
using IcsCompare.Web.Core;
using IcsCompare.Web.Data;
using Microsoft.Data.SqlClient;

var masterCs = Environment.GetEnvironmentVariable("MSSQL_CS");
if (string.IsNullOrWhiteSpace(masterCs))
{
    Console.Error.WriteLine("MSSQL_CS is not set. It must point at a SQL Server master database.");
    return 2;
}

var root = FindRoot();
var sourceDb = "CompareSource";
var targetDb = "CompareTarget";
var failures = new List<string>();

Console.WriteLine("Schema Compare harness");
Console.WriteLine("repo root: " + root);

// ---- connect path: the same calls the connect screen makes, against a real server ----------
try
{
    var info = await ServerProbe.ProbeAsync(masterCs);
    Console.WriteLine($"probe: version {info.Version} (major {info.MajorVersion}), database {info.Database}, collation {info.Collation}");
    Check(!string.IsNullOrEmpty(info.Version), "server properties are read without a null cast");
    Check(info.MajorVersion >= 12, "major version is resolved (falls back to ProductVersion when the property is NULL)");

    // The picker lists only databases a login can open, so a scratch user database has to exist
    // before the list means anything: a fresh container holds nothing but the four system
    // databases, and an empty list would prove nothing about the filter.
    var scratch = "IcsScratchPicker";
    CreateDatabase(masterCs, scratch);
    try
    {
        var databases = await ServerProbe.ListDatabasesAsync(masterCs);
        Console.WriteLine("databases visible by default: " + string.Join(", ", databases.Select(d => d.Name).Take(12)));
        Check(databases.Any(d => d.Name.Equals(scratch, StringComparison.OrdinalIgnoreCase)),
            "the default database list contains a user database that exists on the server");
        var system = new[] { "master", "model", "msdb", "tempdb" };
        Check(!databases.Any(d => system.Contains(d.Name, StringComparer.OrdinalIgnoreCase)),
            "the default database list has no system databases in it");
        var again = await ServerProbe.ListDatabasesAsync(masterCs);
        Check(again.Any(d => d.Name.Equals(scratch, StringComparison.OrdinalIgnoreCase)),
            "a second listing still contains that user database");
        Check(!again.Any(d => d.Name.Equals("master", StringComparison.OrdinalIgnoreCase)),
            "master never appears, there is no option that would bring it back");
        Check(!again.Any(d => d.Name.Equals("tempdb", StringComparison.OrdinalIgnoreCase)),
            "tempdb never appears either");
    }
    finally
    {
        DropDatabase(masterCs, scratch);
    }
}
catch (Exception ex)
{
    failures.Add("connect path threw " + ex.GetType().Name + ": " + ex.Message);
}

CreateDatabase(masterCs, sourceDb);
CreateDatabase(masterCs, targetDb);
var srcCs = WithDatabase(masterCs, sourceDb);
var tgtCs = WithDatabase(masterCs, targetDb);

RunScript(srcCs, Path.Combine(root, "tests/sql/fixture-source.sql"), failures);
RunScript(srcCs, Path.Combine(root, "tests/sql/fixture-bulk.sql"), failures);
RunScript(tgtCs, Path.Combine(root, "tests/sql/fixture-target.sql"), failures);
RunScript(tgtCs, Path.Combine(root, "tests/sql/fixture-bulk.sql"), failures);

var reader = new SchemaReader(new ReadOptions { BatchSize = 100, MaxParallel = 4 });
var sw = Stopwatch.StartNew();
var srcTask = reader.ReadAsync(srcCs, "source", null, CancellationToken.None);
var tgtTask = reader.ReadAsync(tgtCs, "target", null, CancellationToken.None);
await Task.WhenAll(srcTask, tgtTask);
var source = await srcTask;
var target = await tgtTask;
sw.Stop();

Console.WriteLine($"counts {source.Stats.CountPhaseMs} ms / {target.Stats.CountPhaseMs} ms");
Console.WriteLine($"read   {source.Stats.ReadPhaseMs} ms / {target.Stats.ReadPhaseMs} ms");

var catalogProcedures = Scalar(srcCs, "SELECT COUNT(*) FROM sys.procedures WHERE is_ms_shipped = 0");
var catalogTables = Scalar(srcCs, "SELECT COUNT(*) FROM sys.tables WHERE is_ms_shipped = 0");
Check(source.CountOf(ObjectKind.Procedure) == catalogProcedures,
    $"procedure count matches the catalog ({source.CountOf(ObjectKind.Procedure)} vs {catalogProcedures})");
Check(source.CountOf(ObjectKind.Table) == catalogTables,
    $"table count matches the catalog ({source.CountOf(ObjectKind.Table)} vs {catalogTables})");

var result = SchemaComparer.Compare(source, target);

var expected = new (ObjectKind Kind, string Schema, string Name, DiffStatus Status)[]
{
    (ObjectKind.Procedure, "dbo", "SP_ISSUE_SAVE", DiffStatus.Different),
    (ObjectKind.Procedure, "dbo", "SP_WS_ONLY", DiffStatus.Same),
    (ObjectKind.Procedure, "dbo", "SP_CASE_LITERAL", DiffStatus.Different),
    (ObjectKind.Procedure, "dbo", "SP_ONLY_SOURCE", DiffStatus.OnlyInSource),
    (ObjectKind.Procedure, "dbo", "SP_ONLY_TARGET", DiffStatus.OnlyInTarget),
    (ObjectKind.Procedure, "dbo", "إجراء_عربي", DiffStatus.Different),
    (ObjectKind.Procedure, "dbo", "SP_BIG", DiffStatus.Same),
    (ObjectKind.Table, "dbo", "ST_ISSUE", DiffStatus.Different),
    (ObjectKind.Table, "dbo", "ST_NEWTBL", DiffStatus.OnlyInSource),
    (ObjectKind.View, "dbo", "V_ST_ISSUE", DiffStatus.Different),
    (ObjectKind.View, "hr", "V_EMP_LIST", DiffStatus.Same),
    (ObjectKind.Function, "dbo", "FN_EMP_TVF", DiffStatus.OnlyInSource),
    (ObjectKind.Function, "dbo", "FN_ISSUE_TOTAL", DiffStatus.Same),
    (ObjectKind.Trigger, "dbo", "TR_ST_ISSUE_AUD", DiffStatus.OnlyInSource),
    (ObjectKind.Sequence, "dbo", "SEQ_DOC", DiffStatus.Different),
    (ObjectKind.Synonym, "dbo", "SYN_EMP", DiffStatus.Same),
};

foreach (var e in expected)
{
    var key = SchemaObject.SchemaKey(e.Kind, e.Schema, e.Name);
    var found = result.Objects.FirstOrDefault(o => o.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
    if (found == null) failures.Add($"missing from the comparison: {e.Kind} {e.Schema}.{e.Name}");
    else if (found.Status != e.Status)
    {
        var detail = "";
        var key2 = SchemaObject.SchemaKey(e.Kind, e.Schema, e.Name);
        if (source.Objects.TryGetValue(key2, out var so) && target.Objects.TryGetValue(key2, out var to)
            && so.Definition != null && to.Definition != null)
        {
            var fa = TextNormalizer.Flatten(so.Definition);
            var fb = TextNormalizer.Flatten(to.Definition);
            if (fa == fb) detail = " [flattened text is identical, so the hash path is at fault]";
            else
            {
                int i = 0;
                while (i < Math.Min(fa.Length, fb.Length) && fa[i] == fb[i]) i++;
                detail = " [first difference at " + i + ": source \"" +
                         fa.Substring(Math.Max(0, i - 30), Math.Min(60, fa.Length - Math.Max(0, i - 30))) + "\" target \"" +
                         fb.Substring(Math.Max(0, i - 30), Math.Min(60, fb.Length - Math.Max(0, i - 30))) + "\"]";
            }
        }
        failures.Add($"{e.Kind} {e.Schema}.{e.Name}: expected {e.Status}, got {found.Status}{detail}");
    }
}
Check(failures.Count == 0, "all expected object statuses are correct");

var issue = result.Objects.First(o => o.Kind == ObjectKind.Table && o.Name == "ST_ISSUE");
ExpectFacet(issue, "column:AMOUNT", FacetStatus.Changed);
ExpectFacet(issue, "column:ISSUE_DATE", FacetStatus.Changed);
ExpectFacet(issue, "column:VISA_NO", FacetStatus.Added);
ExpectFacet(issue, "column:OLD_FLAG", FacetStatus.Removed);
ExpectFacet(issue, "index:IX_ST_ISSUE_EMP", FacetStatus.Changed);
ExpectFacet(issue, "check:CK_ST_ISSUE_AMT", FacetStatus.Changed);

var arabic = result.Objects.First(o => o.Name == "إجراء_عربي");
Check(arabic.Status == DiffStatus.Different, "Arabic-named procedure is compared and reported as different");

var options = new ScriptOptions { IncludeDestructive = false };
var pass1 = ScriptGenerator.Generate(result, options);
Console.WriteLine($"pass 1: {pass1.Count} statements, {pass1.DestructiveExcluded.Count} destructive excluded");
var applied1 = Apply(tgtCs, pass1, failures);

var after1 = await ReadTarget();
var result2 = SchemaComparer.Compare(source, after1);
var remaining = result2.Objects.Where(o => o.Status != DiffStatus.Same).ToList();
Check(remaining.All(o => o.Name is "SP_ONLY_TARGET" or "V_EMP_LIST" or "ST_ISSUE"),
    "after pass 1 the only differences left are the destructive ones: " + string.Join("; ", remaining.Select(Describe)));

var issue2 = result2.Objects.First(o => o.Kind == ObjectKind.Table && o.Name == "ST_ISSUE");
// By design, pass 1 leaves exactly these: the narrowing type, the NULL to NOT NULL change,
// the index that has to travel with that change, and the column drop.
var expectedLeft1 = new[] { "column:ISSUE_DATE", "column:AMOUNT", "index:IX_ST_ISSUE_EMP", "column:OLD_FLAG" };
var actualLeft1 = issue2.Facets.Select(f => f.Name).OrderBy(x => x).ToArray();
Check(actualLeft1.SequenceEqual(expectedLeft1.OrderBy(x => x)),
    "after pass 1 the table differences left are exactly the destructive set: " + string.Join(" | ", actualLeft1));

var pass2 = ScriptGenerator.Generate(result2, new ScriptOptions
{
    IncludeDestructive = true
});
Console.WriteLine($"pass 2: {pass2.Count} statements");
var applied2 = Apply(tgtCs, pass2, failures);

var after2 = await ReadTarget();
var result3 = SchemaComparer.Compare(source, after2);
var finalDiffs = result3.Objects.Where(o => o.Status != DiffStatus.Same).ToList();
Check(finalDiffs.Count == 0,
    finalDiffs.Count == 0
        ? "after the script the second compare is clean"
        : "after the script the compare is still not clean: " + string.Join("; ", finalDiffs.Take(10).Select(Describe)));

// ---- sync stage: the executor applies a generated script, in one transaction ----------------
var syncDb = "CompareSyncTarget";
CreateDatabase(masterCs, syncDb);
RunScript(WithDatabase(masterCs, syncDb), Path.Combine(root, "tests/sql/fixture-target.sql"), failures);
RunScript(WithDatabase(masterCs, syncDb), Path.Combine(root, "tests/sql/fixture-bulk.sql"), failures);
var syncCs = WithDatabase(masterCs, syncDb);
var syncTargetRequest = RequestFor(masterCs, syncDb);
var syncDir = Path.Combine(Path.GetTempPath(), "ics-sync-" + Guid.NewGuid().ToString("N")[..8]);

var beforeSync = await new SchemaReader(new ReadOptions { BatchSize = 100, MaxParallel = 4 })
    .ReadAsync(syncCs, "target", null, CancellationToken.None);
var syncCompare = SchemaComparer.Compare(source, beforeSync);
var syncScript = ScriptGenerator.Generate(syncCompare, new ScriptOptions
{
    IncludeDestructive = true
});

// the verb has to match what the target actually holds: ALTER for an object that is there,
// CREATE only for an object that is missing. A CREATE on an existing object fails the whole run.
var syncDifferentModules = syncCompare.Objects
    .Where(o => o.Status == DiffStatus.Different && o.Kind is ObjectKind.Procedure or ObjectKind.View or ObjectKind.Function or ObjectKind.Trigger)
    .ToList();
Check(syncDifferentModules.Count > 0, "the sync comparison has different modules to script (" + syncDifferentModules.Count + ")");
var wrongVerb = syncScript.Statements
    .Where(st => syncDifferentModules.Any(o => o.DisplayName == st.ObjectName)
                 && SchemaStatementGuard.FirstVerb(st.Text) != "ALTER")
    .ToList();
Check(wrongVerb.Count == 0, wrongVerb.Count == 0
    ? "every statement for a module that exists on the target is ALTER, never CREATE"
    : "these were not ALTER: " + string.Join("; ", wrongVerb.Select(x => x.ObjectName + " -> " + SchemaStatementGuard.FirstVerb(x.Text))));
Check(syncScript.Statements.All(st => !st.Text.Contains("CREATE OR ALTER", StringComparison.OrdinalIgnoreCase)),
    "no statement relies on CREATE OR ALTER (the target may be older than SQL Server 2016 SP1)");
var syncOnlySource = syncCompare.Objects
    .Where(o => o.Status == DiffStatus.OnlyInSource && o.Kind is ObjectKind.Procedure or ObjectKind.View or ObjectKind.Function or ObjectKind.Trigger)
    .ToList();
Check(syncOnlySource.All(o => syncScript.Statements
        .Where(st => st.ObjectName == o.DisplayName)
        .All(st => SchemaStatementGuard.FirstVerb(st.Text) == "CREATE")),
    "every statement for a module that is missing from the target is CREATE");

// pre-flight: a CREATE aimed at an object the target already has must be refused before anything runs
var existingName = syncDifferentModules[0].DisplayName.Split('.');
var aimedAtExisting = new ScriptStatement
{
    Group = "Create", Kind = "VIEW", ObjectName = syncDifferentModules[0].DisplayName,
    Schema = existingName[0], Name = existingName[1],
    Text = "CREATE VIEW " + syncDifferentModules[0].DisplayName + " AS SELECT 1 AS X;"
};
var aimedAtMissing = new ScriptStatement
{
    Group = "Create", Kind = "VIEW", ObjectName = "dbo.SYNC_PREFLIGHT_MISSING",
    Schema = "dbo", Name = "SYNC_PREFLIGHT_MISSING",
    Text = "CREATE VIEW [dbo].[SYNC_PREFLIGHT_MISSING] AS SELECT 1 AS X;"
};
var refusedCreates = await SyncRunner.PreflightAsync(syncTargetRequest, new List<(int, ScriptStatement)> { (0, aimedAtExisting), (1, aimedAtMissing) });
Check(refusedCreates.Count == 1 && refusedCreates[0].Index == 0,
    refusedCreates.Count == 1 && refusedCreates[0].Index == 0
        ? "pre-flight refuses a CREATE aimed at an object the target already has, and allows one aimed at a missing object"
        : "pre-flight got it wrong: " + string.Join("; ", refusedCreates.Select(c => c.ObjectName)));
var syncOrdered = SyncScript.Groups.SelectMany(g => syncScript.Statements.Where(x => x.Group == g)).ToList();
var syncChosen = syncOrdered.Select((x, i) => (Index: i, Statement: x)).ToList();
Console.WriteLine($"sync: {syncOrdered.Count} statements, {syncOrdered.Count(x => x.Destructive)} destructive");

var syncRun = await SyncRunner.ExecuteAsync(syncTargetRequest, syncChosen, syncOrdered, syncDir);
Check(syncRun.Ok, syncRun.Ok ? "the sync executor committed every statement" : "the sync executor failed: " + syncRun.Error);
Check(syncRun.RollbackFile != null && File.Exists(syncRun.RollbackFile),
    "the script was written to the rollback folder before it ran");
Check(syncRun.Statements.Count(x => x.Ok) == syncOrdered.Count, "every selected statement reports success");

var afterSync = await new SchemaReader(new ReadOptions { BatchSize = 100, MaxParallel = 4 })
    .ReadAsync(syncCs, "target", null, CancellationToken.None);
var afterSyncDiffs = SchemaComparer.Compare(source, afterSync).Objects
    .Where(o => o.Status != DiffStatus.Same).ToList();
Check(afterSyncDiffs.Count == 0, afterSyncDiffs.Count == 0
    ? "after the executor ran, the target matches the source"
    : "after the executor ran, differences remain: " + string.Join("; ", afterSyncDiffs.Take(8).Select(Describe)));

// rollback: the first statement is inside the transaction, the second fails, nothing may stick
var probeTable = "SYNC_ROLLBACK_PROBE";
var createProbe = new ScriptStatement
{
    Group = "Create", Kind = "Table", ObjectName = "dbo." + probeTable,
    Text = $"CREATE TABLE [dbo].[{probeTable}] ([ID] INT NOT NULL);"
};
var brokenProbe = new ScriptStatement
{
    Group = "Create", Kind = "Table", ObjectName = "dbo." + probeTable,
    Text = $"CREATE TABLE [dbo].[{probeTable}] ([ID] INT NOT NULL);"
};
var rollbackRun = await SyncRunner.ExecuteAsync(syncTargetRequest,
    new List<(int, ScriptStatement)> { (0, createProbe), (1, brokenProbe) },
    new List<ScriptStatement> { createProbe, brokenProbe }, syncDir);
Check(!rollbackRun.Ok, "a failing statement fails the run");
Check(rollbackRun.FailedIndex == 1, "the failing statement is named (" + rollbackRun.FailedIndex + ")");
Check(rollbackRun.Statements.Any(x => x.Index == 1 && !x.Ok && !x.Skipped), "the failure carries its own message");
Check(Scalar(masterCs, $"SELECT COUNT(*) FROM [{syncDb}].sys.tables WHERE name = '{probeTable}'") == 0,
    "the transaction rolled back: the table created by the first statement is gone");

var rejected = false;
try
{
    await SyncRunner.ExecuteAsync(syncTargetRequest,
        new List<(int, ScriptStatement)> { (0, new ScriptStatement { Group = "Create", Kind = "Table", ObjectName = "x", Text = "DROP TABLE [dbo].[SYNC_ROLLBACK_PROBE]" }) },
        new List<ScriptStatement> { createProbe }, syncDir);
}
catch (InvalidOperationException) { rejected = true; }
Check(rejected, "a statement that the comparison did not generate is refused");

var report = BuildReport();
Console.WriteLine();
Console.WriteLine(report);
Directory.CreateDirectory(Path.Combine(root, "report"));
File.WriteAllText(Path.Combine(root, "report/report.md"), report);
File.WriteAllText(Path.Combine(root, "report/report.json"), JsonSerializer.Serialize(new
{
    source = new { source.Database, source.MajorVersion, counts = source.Stats.CountPhaseMs, read = source.Stats.ReadPhaseMs, objects = source.Objects.Count },
    target = new { target.Database, target.MajorVersion, counts = target.Stats.CountPhaseMs, read = target.Stats.ReadPhaseMs, objects = target.Objects.Count },
    compareMs = result.CompareMs,
    counts = new { result.Counts.Same, result.Counts.Different, result.Counts.OnlyInSource, result.Counts.OnlyInTarget, result.Counts.Failed },
    pass1 = new { statements = pass1.Count, destructiveExcluded = pass1.DestructiveExcluded.Count, applied = applied1, remaining = remaining.Count },
    pass2 = new { statements = pass2.Count, applied = applied2, remaining = finalDiffs.Count },
    warnings = pass1.Warnings,
    failures
}, new JsonSerializerOptions { WriteIndented = true }));

Console.WriteLine(failures.Count == 0 ? "RESULT: PASS" : "RESULT: FAIL");
return failures.Count == 0 ? 0 : 1;

string BuildReport()
{
    var sb = new StringBuilder();
    sb.AppendLine("# Schema Compare engine report");
    sb.AppendLine();
    sb.AppendLine($"Generated {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC on SQL Server {source.MajorVersion}.0.");
    sb.AppendLine();
    sb.AppendLine("## Read");
    sb.AppendLine();
    sb.AppendLine("| | Source | Target |");
    sb.AppendLine("| --- | --- | --- |");
    sb.AppendLine($"| Objects | {source.Objects.Count} | {target.Objects.Count} |");
    sb.AppendLine($"| Counts phase | {source.Stats.CountPhaseMs} ms | {target.Stats.CountPhaseMs} ms |");
    sb.AppendLine($"| Definitions phase | {source.Stats.ReadPhaseMs} ms | {target.Stats.ReadPhaseMs} ms |");
    sb.AppendLine($"| Batches | {source.Stats.Batches} | {target.Stats.Batches} |");
    sb.AppendLine($"| Failed objects | {source.Stats.ObjectsFailed} | {target.Stats.ObjectsFailed} |");
    sb.AppendLine($"| Code read | {source.Stats.Bytes / 1024} KB | {target.Stats.Bytes / 1024} KB |");
    sb.AppendLine();
    sb.AppendLine("## Counts by type");
    sb.AppendLine();
    sb.AppendLine("| Type | Source | Target | Same | Different | Only in source | Only in target | Failed |");
    sb.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- |");
    foreach (var kind in Enum.GetValues<ObjectKind>())
    {
        var s = source.CountOf(kind);
        var t = target.CountOf(kind);
        if (s == 0 && t == 0) continue;
        var c = result.For(kind);
        sb.AppendLine($"| {kind} | {s} | {t} | {c.Same} | {c.Different} | {c.OnlyInSource} | {c.OnlyInTarget} | {c.Failed} |");
    }
    sb.AppendLine();
    sb.AppendLine($"Compare phase: {result.CompareMs} ms.");
    sb.AppendLine();
    sb.AppendLine("## The script fixes the target");
    sb.AppendLine();
    sb.AppendLine($"- Pass 1, destructive statements excluded: {pass1.Count} statements applied, {applied1} ran without error, {pass1.DestructiveExcluded.Count} destructive statements held back.");
    sb.AppendLine($"- After pass 1, {remaining.Count} differences remain, and they are the destructive ones by design.");
    sb.AppendLine($"- Pass 2, destructive included: {pass2.Count} statements applied, {applied2} ran without error.");
    sb.AppendLine($"- After pass 2, {finalDiffs.Count} differences remain.");
    sb.AppendLine();
    if (pass1.Warnings.Count > 0)
    {
        sb.AppendLine("## Warnings from the generator");
        sb.AppendLine();
        foreach (var w in pass1.Warnings) sb.AppendLine("- " + w);
        sb.AppendLine();
    }
    sb.AppendLine("## Checks");
    sb.AppendLine();
    if (failures.Count == 0) sb.AppendLine("- All checks passed.");
    else foreach (var f in failures) sb.AppendLine("- FAILED: " + f);
    sb.AppendLine();
    sb.AppendLine(failures.Count == 0 ? "**RESULT: PASS**" : "**RESULT: FAIL**");
    return sb.ToString();
}

string Describe(ObjectDiff d)
{
    var parts = d.Facets.Select(f => f.Name + "[" + f.Status + "] src=" + Short(f.SourceText) + " tgt=" + Short(f.TargetText));
    return d.DisplayName + " " + d.Status + " :: " + string.Join(" | ", parts);
}

static string Short(string? s) => s == null ? "-" : (s.Length > 70 ? s[..70] + "..." : s);

void Check(bool ok, string message)
{
    if (!ok) failures.Add(message);
    Console.WriteLine((ok ? "  ok   " : "  FAIL ") + message);
}

void ExpectFacet(ObjectDiff d, string facet, FacetStatus status)
{
    var f = d.Facets.FirstOrDefault(x => x.Name.Equals(facet, StringComparison.OrdinalIgnoreCase));
    if (f == null) failures.Add($"table difference missing: {facet}");
    else if (f.Status != status) failures.Add($"{facet}: expected {status}, got {f.Status}");
    else Console.WriteLine($"  ok   {facet} reported as {status}");
}

async Task<DatabaseSnapshot> ReadTarget()
{
    var r = new SchemaReader(new ReadOptions { BatchSize = 100, MaxParallel = 4 });
    return await r.ReadAsync(tgtCs, "target", null, CancellationToken.None);
}

static string FindRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "tests/sql"))) dir = dir.Parent;
    return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
}

static ConnectionRequest RequestFor(string cs, string database)
{
    var b = new SqlConnectionStringBuilder(cs) { InitialCatalog = database };
    return new ConnectionRequest
    {
        Server = b.DataSource,
        Database = database,
        UserName = b.UserID ?? "",
        Password = b.Password ?? "",
        UseWindowsAuth = b.IntegratedSecurity,
        TrustServerCertificate = b.TrustServerCertificate,
        Encrypt = false
    };
}

static void CreateDatabase(string masterCs, string name)
{
    using var conn = new SqlConnection(masterCs);
    conn.Open();
    using var cmd = new SqlCommand($@"
IF DB_ID(N'{name}') IS NOT NULL
BEGIN
    ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
    DROP DATABASE [{name}];
END
CREATE DATABASE [{name}];", conn);
    cmd.ExecuteNonQuery();
}

static void DropDatabase(string masterCs, string name)
{
    using var conn = new SqlConnection(masterCs);
    conn.Open();
    using var cmd = new SqlCommand($@"
IF DB_ID(N'{name}') IS NOT NULL
BEGIN
    ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
    DROP DATABASE [{name}];
END", conn);
    cmd.ExecuteNonQuery();
}

static string WithDatabase(string cs, string db)
{
    var b = new SqlConnectionStringBuilder(cs) { InitialCatalog = db };
    return b.ConnectionString;
}

static void RunScript(string cs, string path, List<string> failures)
{
    if (!File.Exists(path)) { failures.Add("fixture not found: " + path); return; }
    var text = File.ReadAllText(path);
    using var conn = new SqlConnection(cs);
    conn.Open();
    foreach (var batch in SplitBatches(text))
    {
        if (string.IsNullOrWhiteSpace(batch)) continue;
        using var cmd = new SqlCommand(batch, conn) { CommandTimeout = 300 };
        cmd.ExecuteNonQuery();
    }
}

static int Apply(string cs, SyncScript script, List<string> failures)
{
    var order = new[] { "Drop", "Create", "Alter", "Index and keys", "Permissions" };
    int ok = 0;
    using var conn = new SqlConnection(cs);
    conn.Open();
    foreach (var group in order)
    {
        foreach (var st in script.Statements.Where(s => s.Group == group))
        {
            var batches = SplitBatches(st.Text).Where(b => !string.IsNullOrWhiteSpace(b)).ToList();
            try
            {
                foreach (var batch in batches)
                {
                    using var cmd = new SqlCommand(batch, conn) { CommandTimeout = 300 };
                    cmd.ExecuteNonQuery();
                }
                ok++;
            }
            catch (Exception ex)
            {
                failures.Add($"{st.Group} / {st.ObjectName}: {ex.Message} :: " +
                             batches.FirstOrDefault(b => b.Contains("CREATE") || b.Contains("ALTER") || b.Contains("DROP"))?.Trim().Replace("\n", " ") );
                return ok;   // stop at the first failing statement and report it
            }
        }
    }
    return ok;
}

static IEnumerable<string> SplitBatches(string text)
{
    var sb = new StringBuilder();
    foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
    {
        if (line.Trim().Equals("GO", StringComparison.OrdinalIgnoreCase))
        {
            yield return sb.ToString();
            sb.Clear();
        }
        else sb.AppendLine(line);
    }
    if (sb.Length > 0) yield return sb.ToString();
}

static int Scalar(string cs, string sql)
{
    using var conn = new SqlConnection(cs);
    conn.Open();
    using var cmd = new SqlCommand(sql, conn);
    return Convert.ToInt32(cmd.ExecuteScalar());
}

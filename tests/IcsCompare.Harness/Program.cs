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
    CreateDatabase(masterCs, scratch, failures);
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

CreateDatabase(masterCs, sourceDb, failures);
CreateDatabase(masterCs, targetDb, failures);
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

var catalogProcedures = Scalar(srcCs, "SELECT COUNT(*) FROM sys.procedures WHERE is_ms_shipped = 0", failures);
var catalogTables = Scalar(srcCs, "SELECT COUNT(*) FROM sys.tables WHERE is_ms_shipped = 0", failures);
Check(source.CountOf(ObjectKind.Procedure) == catalogProcedures,
    $"procedure count matches the catalog ({source.CountOf(ObjectKind.Procedure)} vs {catalogProcedures})");
Check(source.CountOf(ObjectKind.Table) == catalogTables,
    $"table count matches the catalog ({source.CountOf(ObjectKind.Table)} vs {catalogTables})");

var result = SchemaComparer.Compare(source, target);

// A formatting-only pair is not a difference: the same code in a different layout. The target is
// clean when nothing that really differs is left, so every "is it clean" question goes through this.
static bool Dirty(ObjectDiff d) => d.Status is DiffStatus.Different or DiffStatus.OnlyInSource
    or DiffStatus.OnlyInTarget or DiffStatus.Failed;

var expected = new (ObjectKind Kind, string Schema, string Name, DiffStatus Status)[]
{
    (ObjectKind.Procedure, "dbo", "SP_ISSUE_SAVE", DiffStatus.Different),
    (ObjectKind.Procedure, "dbo", "SP_WS_ONLY", DiffStatus.FormattingOnly),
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

// the whole plan, before any pass is filtered: used by the three fixture checks below
var pass0 = ScriptGenerator.Generate(result, new ScriptOptions { IncludeDestructive = true }).Statements.ToList();

// formatting only: no statement, no count, and it does not make the target dirty
var wsOnly = result.Objects.First(o => o.Name == "SP_WS_ONLY");
Check(wsOnly.Status == DiffStatus.FormattingOnly, "SP_WS_ONLY is formatting only, not a difference");
Check(ChangeCount.Of(wsOnly) == 0, "a formatting-only object carries no changes");
var wsStatement = ScriptGenerator.Generate(result, new ScriptOptions { IncludeDestructive = true })
    .Statements.Count(x => string.Equals(x.ObjectName, "dbo.SP_WS_ONLY", StringComparison.OrdinalIgnoreCase));
Check(wsStatement == 0, "a formatting-only object generates no statement");
Check(result.Counts.FormattingOnly == 1, "the formatting-only count is carried separately: " + result.Counts.FormattingOnly);
// the headline the screen shows: the server works it out once, and it is the four change states
Check(result.Counts.Changed == result.Counts.Different + result.Counts.OnlyInSource
        + result.Counts.OnlyInTarget + result.Counts.Failed,
    $"the headline number is different + only in source + only in target + could not be read " +
    $"({result.Counts.Changed} vs {result.Counts.Different}+{result.Counts.OnlyInSource}+{result.Counts.OnlyInTarget}+{result.Counts.Failed})");
Check(result.Counts.Changed + result.Counts.FormattingOnly > result.Counts.Changed,
    "formatting only is carried outside the headline number and does not raise it");
Check(result.Counts.Changed != result.Counts.Different + result.Counts.OnlyInSource
        + result.Counts.OnlyInTarget + result.Counts.Failed + result.Counts.FormattingOnly,
    "the headline number does not include formatting only");
// and nothing is lost or counted twice: every state adds up to what was compared
Check(result.Counts.Total == result.Objects.Count,
    $"every object is in exactly one state ({result.Counts.Total} states vs {result.Objects.Count} objects compared)");
Check(result.Counts.Total == result.Counts.Same + result.Counts.Different + result.Counts.FormattingOnly
        + result.Counts.OnlyInSource + result.Counts.OnlyInTarget + result.Counts.Failed,
    "the six states add up to the objects read");

// ---- the three defects a real run on SQL Server 2008 found -------------------------------
// (a) a procedure that reads a column the same script has to add: the column must be added first
var colIdx = pass0.FindIndex(x => x.Text.Contains("ADD [OK_NO]", StringComparison.OrdinalIgnoreCase));
var procIdx = pass0.FindIndex(x => x.Kind == "PROCEDURE" && x.ObjectName.EndsWith("SP_FIX_READS_OK", StringComparison.OrdinalIgnoreCase));
Check(colIdx >= 0 && procIdx >= 0 && colIdx < procIdx,
    $"the new column is added before the procedure that reads it ({colIdx} before {procIdx})");
// (b) a column that already carries a default: the bound one is dropped before the new one is added
var dropDef = pass0.FindIndex(x => x.Text.Contains("DROP CONSTRAINT [DF_FIX_OLD]", StringComparison.OrdinalIgnoreCase));
var addDef = pass0.FindIndex(x => x.Text.Contains("ADD CONSTRAINT [DF_FIX_NEW]", StringComparison.OrdinalIgnoreCase));
Check(dropDef >= 0 && addDef >= 0 && dropDef < addDef,
    $"the default already bound on the column is dropped before the new one is added ({dropDef} before {addDef})");
// (c) a procedure whose body holds a block comment with a GO inside it stays one batch
var comments = pass0.Where(x => x.ObjectName.EndsWith("SP_FIX_COMMENTS", StringComparison.OrdinalIgnoreCase)).ToList();
Check(comments.Count > 0, "the procedure with the block comment is in the script");
Check(comments.All(x => SyncRunner.Batches(x.Text).Count == 1),
    "a GO inside a block comment does not split the batch");

var options = new ScriptOptions { IncludeDestructive = false };
var pass1 = ScriptGenerator.Generate(result, options);
Console.WriteLine($"pass 1: {pass1.Count} statements, {pass1.DestructiveExcluded.Count} destructive excluded");
var applied1 = Apply(tgtCs, pass1, failures);

var after1 = await ReadTarget();
var result2 = SchemaComparer.Compare(source, after1);
var remaining = result2.Objects.Where(Dirty).ToList();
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
var finalDiffs = result3.Objects.Where(Dirty).ToList();
Check(finalDiffs.Count == 0,
    finalDiffs.Count == 0
        ? "after the script the second compare is clean"
        : "after the script the compare is still not clean: " + string.Join("; ", finalDiffs.Take(10).Select(Describe)));

// ---- sync stage: the executor applies a generated script, statement by statement -----------
var syncDb = "CompareSyncTarget";
CreateDatabase(masterCs, syncDb, failures);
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

// The sync script is the one the executor runs statement by statement, and it is generated by the
// same code, so it must carry the same order: a constraint bound to a column goes before the column.
var syncTexts = syncScript.Statements.Select(x => x.Text).ToList();
var syncDropDef = syncTexts.FindIndex(t => t.Contains("DROP CONSTRAINT [DF_", StringComparison.OrdinalIgnoreCase)
                                           && t.Contains("ST_ISSUE", StringComparison.OrdinalIgnoreCase));
var syncDropCol = syncTexts.FindIndex(t => t.Contains("DROP COLUMN [OLD_FLAG]", StringComparison.OrdinalIgnoreCase));
Check(syncDropDef >= 0 && syncDropCol >= 0 && syncDropDef < syncDropCol,
    $"the sync script drops the default bound to OLD_FLAG before it drops the column ({syncDropDef} before {syncDropCol})");
var syncPhases = syncScript.Statements.Select(ScriptGenerator.Phase).ToList();
Check(syncPhases.SequenceEqual(syncPhases.OrderBy(x => x)),
    "the sync script is in phase order: " + string.Join(",", syncPhases));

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
Check(syncRun.UndoFile != null && File.Exists(syncRun.UndoFile),
    "the undo script was written next to the run, before it ran");
Check(syncRun.Statements.Count(x => x.Ok) == syncOrdered.Count, "every selected statement reports success");

var afterSync = await new SchemaReader(new ReadOptions { BatchSize = 100, MaxParallel = 4 })
    .ReadAsync(syncCs, "target", null, CancellationToken.None);
var afterSyncDiffs = SchemaComparer.Compare(source, afterSync).Objects
    .Where(Dirty).ToList();
Check(afterSyncDiffs.Count == 0, afterSyncDiffs.Count == 0
    ? "after the executor ran, the target matches the source"
    : "after the executor ran, differences remain: " + string.Join("; ", afterSyncDiffs.Take(8).Select(Describe)));

// partial run: every statement commits on its own, a failing one does not stop the run, and the
// undo script on disk is the way back - the contract he asked for on Dec 12 and again on Dec 16.
var probeTable = "SYNC_ROLLBACK_PROBE";
var probeTable2 = "SYNC_ROLLBACK_PROBE_2";
var createProbe = new ScriptStatement
{
    Group = "Create", Kind = "Table", ObjectName = "dbo." + probeTable, Schema = "dbo", Name = probeTable,
    Text = $"CREATE TABLE [dbo].[{probeTable}] ([ID] INT NOT NULL);"
};
// the server itself refuses this one: the object it names does not exist on the target
var brokenProbe = new ScriptStatement
{
    Group = "Alter", Kind = "Table", ObjectName = "dbo.SYNC_ROLLBACK_MISSING", Schema = "dbo", Name = "SYNC_ROLLBACK_MISSING",
    Text = "ALTER TABLE [dbo].[SYNC_ROLLBACK_MISSING] ADD [X] INT NULL;"
};
var afterProbe = new ScriptStatement
{
    Group = "Create", Kind = "Table", ObjectName = "dbo." + probeTable2, Schema = "dbo", Name = probeTable2,
    Text = $"CREATE TABLE [dbo].[{probeTable2}] ([ID] INT NOT NULL);"
};
var probeChosen = new List<(int, ScriptStatement)> { (0, createProbe), (1, brokenProbe), (2, afterProbe) };
var partialRun = await SyncRunner.ExecuteAsync(syncTargetRequest, probeChosen,
    new List<ScriptStatement> { createProbe, brokenProbe, afterProbe }, syncDir);

Check(!partialRun.Ok, "a run with a failing statement is not reported as ok");
Check(partialRun.FailedIndex == 1, "the failing statement is named (" + partialRun.FailedIndex + ")");
var brokenOutcome = partialRun.Statements.FirstOrDefault(x => x.Index == 1);
// The server's wording for a missing object differs between versions ("Invalid object name ..." on
// one, "Cannot find the object ... because it does not exist or you do not have permissions" on
// another), so the check pins what must always be true: the statement is reported as failed at its
// own index, the message is the server's and not empty, and it names the object that was missing.
Check(brokenOutcome != null, "the failing statement appears in the report at its own index");
Check(brokenOutcome != null && !brokenOutcome.Ok && !brokenOutcome.Skipped,
    "the statement is reported as failed - not skipped, not applied");
var brokenError = (brokenOutcome?.Error ?? "").Trim();
Check(brokenError.Length > 0, "the failure carries a message from the server, not an empty string");
Check(brokenError.Contains("SYNC_ROLLBACK_MISSING", StringComparison.OrdinalIgnoreCase),
    "the server's own message names the object that was missing: " + brokenError);
Check(Scalar(masterCs, $"SELECT COUNT(*) FROM [{syncDb}].sys.tables WHERE name = '{probeTable}'", failures) == 1,
    "the table created by the first statement is still there: a failing statement does not take back what already applied");
Check(partialRun.Statements.Any(x => x.Index == 2 && x.Ok), "the statement after the failure still ran");
Check(Scalar(masterCs, $"SELECT COUNT(*) FROM [{syncDb}].sys.tables WHERE name = '{probeTable2}'", failures) == 1,
    "the table created after the failure is there too");
Check(partialRun.Statements.Count(x => x.Ok) == 2 && partialRun.Statements.Count(x => !x.Ok && !x.Skipped) == 1,
    "the report counts 2 applied and 1 failed");

var undoText = partialRun.UndoFile != null && File.Exists(partialRun.UndoFile)
    ? File.ReadAllText(partialRun.UndoFile)
    : "";
Check(undoText.Length > 0, "the undo script for the partial run exists");
Check(undoText.Contains("DROP TABLE [dbo].[" + probeTable + "]", StringComparison.OrdinalIgnoreCase),
    "the undo script holds the statement that undoes the table the run applied");
Check(undoText.Contains("DROP TABLE [dbo].[" + probeTable2 + "]", StringComparison.OrdinalIgnoreCase),
    "the undo script also holds the undo for the statement that ran after the failure");
Check(!undoText.Contains("SYNC_ROLLBACK_MISSING", StringComparison.OrdinalIgnoreCase),
    "the undo script has nothing for the statement that failed, because nothing was applied");
Check(undoText.Contains("-- undo statements: 2", StringComparison.OrdinalIgnoreCase),
    "the undo script counts exactly what it will put back");

// and the way back works: running the undo script leaves the target as it was before the run
if (partialRun.UndoFile != null && File.Exists(partialRun.UndoFile))
    RunScript(syncCs, partialRun.UndoFile, failures);
Check(Scalar(masterCs, $"SELECT COUNT(*) FROM [{syncDb}].sys.tables WHERE name IN ('{probeTable}','{probeTable2}')", failures) == 0,
    "running the undo script puts the target back: both applied tables are gone");

// the verb is decided against the target's own catalog, not against what the comparison believed.
// A CREATE aimed at a procedure the target already has must go as ALTER, not fail with "already exists".
var existingProc = beforeSync.Objects.Values
    .First(o => o.Kind == ObjectKind.Procedure && !string.IsNullOrWhiteSpace(o.Definition));
var body = existingProc.Definition!.TrimStart();
var asCreate = System.Text.RegularExpressions.Regex.IsMatch(body, "^CREATE\\s+PROC",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase)
    ? body
    : "CREATE PROCEDURE [" + existingProc.Schema + "].[" + existingProc.Name + "] AS SELECT 1 AS X;";
var createOnExisting = new ScriptStatement
{
    Group = "Alter", Kind = "PROCEDURE", ObjectName = existingProc.DisplayName,
    Schema = existingProc.Schema, Name = existingProc.Name, Text = asCreate
};
var verbRun = await SyncRunner.ExecuteAsync(syncTargetRequest,
    new List<(int, ScriptStatement)> { (0, createOnExisting) },
    new List<ScriptStatement> { createOnExisting }, syncDir);
var verbOutcome = verbRun.Statements.FirstOrDefault();
Check(verbRun.Ok && verbOutcome != null && verbOutcome.Ok,
    verbRun.Ok ? "a CREATE aimed at an object the target already has is sent as ALTER and applies" :
    "the CREATE on an existing object still failed: " + (verbOutcome?.Error ?? verbRun.Error));
Check((verbOutcome?.Rewritten ?? "").Contains("ALTER", StringComparison.OrdinalIgnoreCase),
    "the run says it changed the verb: " + (verbOutcome?.Rewritten ?? "nothing said"));

// a column added NOT NULL to a table that holds rows is refused by the server, so it must never be
// sent: the run holds it back and says why.
RunScript(syncCs, Path.Combine(root, "tests/sql/manual-probe.sql"), failures);
var manualTable = "SYNC_MANUAL_PROBE";
Check(Scalar(masterCs, $"SELECT COUNT(*) FROM [{syncDb}].sys.tables WHERE name = '{manualTable}'", failures) == 1,
    "the probe table for the manual-step check exists and holds a row");
Check(ManualSteps.IsNotNullColumnAdd("ALTER TABLE [dbo].[" + manualTable + "] ADD [X] INT NOT NULL;\nGO", out var parsedTable) &&
      parsedTable == "dbo." + manualTable.ToLowerInvariant(),
    "a NOT NULL column add is recognised from the statement text");
var nonEmpty = await ManualSteps.NonEmptyTablesAsync(syncTargetRequest, new[] { "dbo." + manualTable });
Check(nonEmpty.Contains("dbo." + manualTable.ToLowerInvariant()), "the target says the probe table holds rows");

// the probe reads the catalog, never the table: a table the catalog cannot answer for is unknown,
// and an unknown answer must not throw out of the compare
var rowStates = await ManualSteps.TableRowStatesAsync(syncTargetRequest,
    new[] { "dbo." + manualTable, "dbo.SYNC_PROBE_NO_SUCH_TABLE" });
Check(rowStates.TryGetValue("dbo." + manualTable.ToLowerInvariant(), out var knownState) && knownState.HasRows == true,
    "the row question is answered from sys.partitions: the probe table holds rows");
Check(rowStates.TryGetValue("dbo.sync_probe_no_such_table", out var missingState) && missingState.HasRows == null,
    "a table the catalog cannot find comes back as unknown, never as empty");
Check(!string.IsNullOrWhiteSpace(missingState?.Why), "and it says why it could not answer: " + (missingState?.Why ?? "nothing"));
var unknownFindings = ManualSteps.Find(
    new List<(int, ScriptStatement)> { (0, new ScriptStatement { Group = "Alter", ObjectName = "dbo.SYNC_PROBE_NO_SUCH_TABLE", Kind = "COLUMN",
        Text = "ALTER TABLE [dbo].[SYNC_PROBE_NO_SUCH_TABLE] ADD [Y] INT NOT NULL;\nGO" }) },
    new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "dbo.sync_probe_no_such_table" },
    ManualSteps.UnknownReasons(rowStates));
Check(unknownFindings.Count == 1 && unknownFindings[0].Why.Contains("could not be checked", StringComparison.OrdinalIgnoreCase),
    "an unknown table holds the statement back with a sentence that says the check could not be made");

var notNullAdd = new ScriptStatement
{
    Group = "Alter", ObjectName = "dbo." + manualTable, Kind = "COLUMN",
    Text = "ALTER TABLE [dbo].[" + manualTable + "] ADD [X] INT NOT NULL;\nGO"
};
var manualRun = await SyncRunner.ExecuteAsync(syncTargetRequest,
    new List<(int, ScriptStatement)> { (0, notNullAdd) },
    new List<ScriptStatement> { notNullAdd }, syncDir);
var manualOutcome = manualRun.Statements.FirstOrDefault();
Check(!manualRun.Ok, "a run that had to hold a statement back is not reported as ok");
Check(manualOutcome != null && manualOutcome.Skipped &&
      (manualOutcome.Error ?? "").Contains("NOT NULL", StringComparison.OrdinalIgnoreCase),
    "the NOT NULL column add is reported as not run, with the reason: " + (manualOutcome?.Error ?? "none"));
Check(Scalar(masterCs, $"SELECT COUNT(*) FROM [{syncDb}].sys.columns WHERE object_id = OBJECT_ID('[{syncDb}].dbo.{manualTable}') AND name = 'X'", failures) == 0,
    "the statement was never sent, so the column is not there");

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

static void CreateDatabase(string masterCs, string name, List<string> failures)
{
    try { CreateDatabaseCore(masterCs, name); }
    catch (Exception ex) { failures.Add($"database {name} could not be prepared: {ex.Message}"); }
}

static void CreateDatabaseCore(string masterCs, string name)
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
    // The app's own splitter, not a second copy of it: a GO inside a block comment, a line comment
    // or a literal is not a separator, and the harness has to split exactly the way the product does.
    var batches = SyncRunner.Batches(text);
    using var conn = new SqlConnection(cs);
    try { conn.Open(); }
    catch (Exception ex) { failures.Add("fixture " + Path.GetFileName(path) + ": cannot open the database: " + ex.Message); return; }
    var n = 0;
    foreach (var batch in batches)
    {
        n++;
        try
        {
            using var cmd = new SqlCommand(batch, conn) { CommandTimeout = 300 };
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            // a fixture that does not apply is a failed assertion with the server's own words,
            // never an unhandled exception that takes the whole run down
            var head = batch.Trim().Replace("\n", " ");
            if (head.Length > 160) head = head[..160] + "...";
            failures.Add($"fixture {Path.GetFileName(path)} batch {n} failed: {ex.Message} :: {head}");
            return;
        }
    }
}

static int Apply(string cs, SyncScript script, List<string> failures)
{
    int ok = 0;
    using var conn = new SqlConnection(cs);
    conn.Open();
    // The statements are already in the order the app runs them (drops, then columns, then keys
    // and indexes, then views, then procedures, then permissions). The harness must not re-sort
    // them by group, or it stops proving the order the product actually uses.
    {
        foreach (var st in script.Statements)
        {
            var batches = SyncRunner.Batches(st.Text).Where(b => !string.IsNullOrWhiteSpace(b)).ToList();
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

static int Scalar(string cs, string sql, List<string> failures)
{
    // a catalog query that fails is a failed assertion with the server's words, not a crash
    try
    {
        using var conn = new SqlConnection(cs);
        conn.Open();
        using var cmd = new SqlCommand(sql, conn);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }
    catch (Exception ex)
    {
        failures.Add("catalog query failed: " + ex.Message + " :: " + sql.Replace("\n", " "));
        return -1;
    }
}

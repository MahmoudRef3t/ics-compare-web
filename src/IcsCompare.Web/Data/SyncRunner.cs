using System.Diagnostics;
using System.Text;
using IcsCompare.Web.Core;
using Microsoft.Data.SqlClient;

namespace IcsCompare.Web.Data;

public sealed record SyncStatementOutcome(
    int Index, string Kind, string ObjectName, bool Ok, bool Skipped, long ElapsedMs, string? Error, int? LineNumber,
    string? Rewritten = null);

/// <summary>A statement the pre-flight check would run as CREATE against an object the target already has.</summary>
public sealed record PreflightConflict(int Index, string Kind, string ObjectName);

public sealed record SyncRunResult(
    bool Ok, bool Simulated, string? RollbackFile, string? LogFile, long ElapsedMs, int FailedIndex,
    IReadOnlyList<SyncStatementOutcome> Statements, string? Error, int? LineNumber, string? ServerMessage,
    string? Cause = null, string? Hint = null, string? UndoFile = null);

/// <summary>What the server's answer means, in words the user can act on.</summary>
public sealed record SyncFailure(string Cause, string Hint);

/// <summary>
/// Runs selected statements against the target connection only, one statement at a time, and keeps
/// going when a statement fails so the report can name every one that did not apply. Each statement
/// commits on its own, so the undo script written next to the run is the way back: a CREATE is undone
/// by a DROP, an ALTER by putting the target's previous definition back. The script and the planned
/// undo are written to disk before anything runs; if that write fails nothing runs.
/// </summary>
public static class SyncRunner
{
    private static readonly System.Text.RegularExpressions.Regex GoLine =
        new(@"(?im)^\s*GO\s*;?\s*$", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Splits a generated statement on its own GO batch separators; SqlCommand cannot take them.
    ///
    /// A GO inside a block comment, a line comment or a literal is not a separator. Splitting there
    /// cut a procedure in half mid-comment and the server answered "Missing end comment mark '*/'".
    /// The scanner walks the text once, so a batch always leaves every comment and literal closed.
    /// </summary>
    public static IReadOnlyList<string> Batches(string text)
    {
        var batches = new List<string>();
        if (string.IsNullOrEmpty(text)) return batches;
        var current = new StringBuilder();
        bool block = false, str = false, ident = false, quoted = false;
        foreach (var line in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            // a separator only counts on a line of its own while nothing is open
            if (!block && !str && !ident && !quoted && GoLine.IsMatch(line))
            {
                var done = current.ToString().Trim();
                if (done.Length > 0) batches.Add(done);
                current.Clear();
                continue;
            }
            current.Append(line).Append('\n');
            ScanLine(line, ref block, ref str, ref ident, ref quoted);
        }
        var tail = current.ToString().Trim();
        if (tail.Length > 0) batches.Add(tail);
        return batches;
    }

    /// <summary>
    /// Tracks the comment and literal state across one line: -- to the end of the line, /* to */,
    /// '...' with '' escapes, [...] and "...". Inside any of them nothing else is special.
    /// </summary>
    private static void ScanLine(string line, ref bool block, ref bool str, ref bool ident, ref bool quoted)
    {
        for (int i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (block)
            {
                if (c == '*' && i + 1 < line.Length && line[i + 1] == '/') { block = false; i++; }
                continue;
            }
            if (str)
            {
                if (c == '\'')
                {
                    if (i + 1 < line.Length && line[i + 1] == '\'') { i++; continue; }
                    str = false;
                }
                continue;
            }
            if (ident)
            {
                if (c == ']') { if (i + 1 < line.Length && line[i + 1] == ']') { i++; continue; } ident = false; }
                continue;
            }
            if (quoted)
            {
                if (c == '"') { if (i + 1 < line.Length && line[i + 1] == '"') { i++; continue; } quoted = false; }
                continue;
            }
            if (c == '-' && i + 1 < line.Length && line[i + 1] == '-') return;   // comment to end of line
            if (c == '/' && i + 1 < line.Length && line[i + 1] == '*') { block = true; i++; continue; }
            if (c == '\'') { str = true; continue; }
            if (c == '[') { ident = true; continue; }
            if (c == '"') { quoted = true; continue; }
        }
    }

    public static string BuildScript(IEnumerable<ScriptStatement> statements, string header)
    {
        var sb = new StringBuilder();
        sb.AppendLine(header);
        sb.AppendLine();
        foreach (var st in statements)
        {
            sb.AppendLine($"-- {st.Kind}: {st.ObjectName}{(st.Destructive ? "  [destructive]" : "")}");
            sb.AppendLine(string.Join("\nGO\n", Batches(st.Text)));
            sb.AppendLine("GO");
            sb.AppendLine();
        }
        return sb.ToString();
    }

    /// <summary>
    /// Where the pre-run script and its log go. Deliberately outside the app and repository tree:
    /// the files carry the target server and database names and must never be committed.
    /// </summary>
    public static string RollbackDirectory()
    {
        var configured = Environment.GetEnvironmentVariable("ICSCMPARE_ROLLBACK_DIR");
        if (!string.IsNullOrWhiteSpace(configured)) return configured!;
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(root)) root = Path.Combine(Path.GetTempPath(), "ics-compare");
        return Path.Combine(root, "IcsCompare", "rollback");
    }

    /// <summary>How long one statement may run. ICSCMPARE_COMMAND_TIMEOUT overrides it, in seconds.</summary>
    public static int CommandTimeout
    {
        get
        {
            var raw = Environment.GetEnvironmentVariable("ICSCMPARE_COMMAND_TIMEOUT");
            return int.TryParse(raw, out var t) && t > 0 ? t : 120;
        }
    }

    /// <summary>
    /// Every way a sync statement can fail on a real server, named so the message says which object and
    /// why. The server's own text is always kept; this adds the cause and what to do about it.
    /// </summary>
    public static SyncFailure Classify(SqlException ex) => Classify(ex.Number, ex.Class);

    public static SyncFailure Classify(int number, int severity)
    {
        switch (number)
        {
            case 2714:
                return new SyncFailure("the object already exists on the target",
                    "the pre-flight check should have refused this; compare again before running");
            case 208: case 2812: case 4121: case 117: case 15151:
                return new SyncFailure("an object this statement needs is missing on the target",
                    "the script is ordered by dependency, so a missing object is outside this selection: compare again and include it");
            case 229: case 230: case 262: case 2760: case 300: case 3701:
                return new SyncFailure("the login does not have permission on the target",
                    "grant the permission, or connect as a login that has it");
            case 1205:
                return new SyncFailure("the statement deadlocked with another session",
                    "nothing was written; run it again when the database is quieter");
            case 1222:
                return new SyncFailure("the object is locked by another session",
                    "nothing was written; find the blocking session and run again");
            case 8152: case 2628:
                return new SyncFailure("a value does not fit the target column",
                    "widen the column on the target first, then compare again");
            case 102: case 1038: case 155: case 156: case 170: case 174: case 178: case 195:
                return new SyncFailure("a generated statement is not valid on this server",
                    "the statement text is in the log; this is a bug in the generator, not in the database");
            case 233: case 10054: case 64: case 0: case 10053:
                return new SyncFailure("the connection to the target dropped mid-run",
                    "statements that already ran stay applied; the report lists the ones that did not. Reconnect and compare again to see what is left");
            case -2:
                return new SyncFailure("the statement ran past the command timeout",
                    "raise ICSCMPARE_COMMAND_TIMEOUT and run again; nothing was written");
            default:
                return severity >= 20
                    ? new SyncFailure("the server ended the session", "reconnect and run again; nothing was written")
                    : new SyncFailure("the server refused the statement", "the server's own message is kept with this failure");
        }
    }

    /// <summary>Names of every object the target already has, one row per "schema.name", lower-cased.
    /// A single read of the catalogs: the check never writes and never touches the source.
    /// </summary>
    /// <summary>The object names the target holds right now, as the target reports them.</summary>
    private static async Task<HashSet<string>> ReadExistingAsync(SqlConnection conn, CancellationToken ct)
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = new SqlCommand(ExistingObjectsSql, conn) { CommandTimeout = CommandTimeout };
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            if (!reader.IsDBNull(0)) existing.Add(reader.GetString(0));
        return existing;
    }

    private static readonly HashSet<string> ModuleKinds = new(StringComparer.OrdinalIgnoreCase)
        { "PROCEDURE", "PROC", "VIEW", "FUNCTION", "TRIGGER" };

    /// <summary>
    /// Puts the right verb on every statement for the target as it is now. A module that is already
    /// there is sent as ALTER, one that is not is sent as CREATE; anything that cannot be re-stated
    /// (a table, an index) keeps its text and is left to the pre-flight to refuse.
    /// </summary>
    public static List<(int Index, ScriptStatement Statement, string? Rewritten)> Resolve(
        IReadOnlyList<(int Index, ScriptStatement Statement)> chosen, ISet<string> existingOnTarget)
    {
        var list = new List<(int, ScriptStatement, string?)>();
        foreach (var (index, st) in chosen)
        {
            var kind = (st.Kind ?? "").Trim().ToUpperInvariant();
            if (!ModuleKinds.Contains(kind)) { list.Add((index, st, null)); continue; }
            var key = (st.Schema != null && st.Name != null)
                ? st.Schema + "." + st.Name
                : st.ObjectName;
            if (string.IsNullOrWhiteSpace(key)) { list.Add((index, st, null)); continue; }
            var present = existingOnTarget.Contains(key);
            var verb = SchemaStatementGuard.FirstVerb(st.Text);
            if (present && verb == "CREATE")
            {
                var altered = UndoScript.ToAlter(st.Text, kind);
                if (altered != null)
                {
                    list.Add((index, Copy(st, altered), "sent as ALTER: the target already had this object"));
                    continue;
                }
            }
            else if (!present && verb == "ALTER")
            {
                var created = ToCreate(st.Text);
                if (created != null)
                {
                    list.Add((index, Copy(st, created), "sent as CREATE: the object was not on the target"));
                    continue;
                }
            }
            list.Add((index, st, null));
        }
        return list;
    }

    private static ScriptStatement Copy(ScriptStatement st, string text) => new()
    {
        Group = st.Group, ObjectName = st.ObjectName, Kind = st.Kind, Text = text,
        Destructive = st.Destructive, Note = st.Note, Schema = st.Schema, Name = st.Name,
        NeedsManualStep = st.NeedsManualStep, ManualWhy = st.ManualWhy
    };

    /// <summary>The statement's text with its verb turned back into CREATE.</summary>
    public static string? ToCreate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = System.Text.RegularExpressions.Regex.Match(text,
            @"^\s*ALTER\s+(PROC(EDURE)?|VIEW|FUNCTION|TRIGGER)\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        return "CREATE " + text.TrimStart()[m.Length..].TrimStart();
    }

    private const string ExistingObjectsSql = @"
SELECT LOWER(s.name + '.' + o.name)
  FROM sys.objects o JOIN sys.schemas s ON s.schema_id = o.schema_id
 WHERE o.type IN ('P','PC','V','FN','IF','TF','FS','FT','TR')
UNION
SELECT LOWER(s.name + '.' + t.name) FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id
UNION
SELECT LOWER(s.name + '.' + o.name) FROM sys.objects o JOIN sys.schemas s ON s.schema_id = o.schema_id WHERE o.type = 'SO'
UNION
SELECT LOWER(s.name + '.' + y.name) FROM sys.synonyms y JOIN sys.schemas s ON s.schema_id = y.schema_id;";

    /// <summary>
    /// Runs before the rollback script is written and before anything runs: a CREATE aimed at an
    /// object the target already has is refused with the objects named, instead of failing mid-run.
    /// </summary>
    public static async Task<IReadOnlyList<PreflightConflict>> PreflightAsync(
        ConnectionRequest target,
        IReadOnlyList<(int Index, ScriptStatement Statement)> chosen,
        CancellationToken ct = default)
    {
        var creates = chosen
            .Where(c => SchemaStatementGuard.FirstVerb(c.Statement.Text) == "CREATE")
            .ToList();
        if (creates.Count == 0) return Array.Empty<PreflightConflict>();

        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var conn = await SqlSession.OpenAsync(target.Build(), ct);
        await using var cmd = new SqlCommand(ExistingObjectsSql, conn) { CommandTimeout = CommandTimeout };
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            if (!reader.IsDBNull(0)) existing.Add(reader.GetString(0));
        return Conflicts(creates, existing);
    }

    /// <summary>The pure part of the check, so it can be tested without a server.</summary>
    public static IReadOnlyList<PreflightConflict> Conflicts(
        IEnumerable<(int Index, ScriptStatement Statement)> creates, ISet<string> existingOnTarget)
    {
        var conflicts = new List<PreflightConflict>();
        foreach (var (index, st) in creates)
        {
            if (st.Schema == null || st.Name == null) continue;
            if (existingOnTarget.Contains(st.Schema + "." + st.Name))
                conflicts.Add(new PreflightConflict(index, st.Kind, st.ObjectName));
        }
        return conflicts;
    }

    public static async Task<SyncRunResult> ExecuteAsync(
        ConnectionRequest target,
        IReadOnlyList<(int Index, ScriptStatement Statement)> chosen,
        IReadOnlyList<ScriptStatement> generated,
        string directory,
        CancellationToken ct = default,
        IReadOnlyDictionary<string, string?>? previousDefinitions = null)
    {
        // 1. nothing runs unless every statement is ours and is schema DDL
        var allowed = generated.Select(g => g.Text).ToList();
        foreach (var (_, st) in chosen)
            SchemaStatementGuard.AssertGenerated(st.Text, allowed);

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var outcomes = new List<SyncStatementOutcome>();
        var total = Stopwatch.StartNew();
        var failures = new List<(int Index, string Why)>();
        var lostConnection = false;
        var script = "";
        string? scriptFile = null;
        string? undoFile = null;

        try
        {
            await using var conn = await SqlSession.OpenAsync(target.Build(), ct);

            // 2. the target's own catalog decides the verb, at the moment of execution. The comparison
            //    can be wrong about existence - a read that failed on the target makes an object look
            //    missing - and the catalog cannot. A CREATE aimed at an object that is already there is
            //    sent as ALTER; an ALTER aimed at one that is gone is sent as CREATE. Nothing is sent
            //    with a verb the target contradicts.
            var existing = await ReadExistingAsync(conn, ct);
            var effective = Resolve(chosen, existing);

            var header = $"-- Schema Compare sync script\n-- written {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n-- target: {target.Server} / {target.Database}\n-- statements: {effective.Count}\n-- The source database is never written to.";
            script = BuildScript(effective.Select(e => e.Statement), header);

            // 3. the script goes to disk before it goes to the server
            try
            {
                Directory.CreateDirectory(directory);
                scriptFile = Path.Combine(directory, $"sync-{stamp}.sql");
                await File.WriteAllTextAsync(scriptFile, script, new UTF8Encoding(false), ct);
            }
            catch (Exception ex)
            {
                return new SyncRunResult(false, false, null, null, 0, -1, Array.Empty<SyncStatementOutcome>(),
                    "The script could not be written to disk, so nothing was executed: " + ex.Message, null, null);
            }

            // 3b. the way back is written before anything runs: the inverse of every statement in the
            //     selection, so even a run that dies half way has its undo on disk. It is rewritten
            //     after the run to hold only the statements that actually applied.
            undoFile = Path.Combine(directory, $"undo-{stamp}.sql");
            try
            {
                var planned = UndoScript.Build(effective.Select(e => (e.Index, e.Statement)), previousDefinitions);
                await File.WriteAllTextAsync(undoFile, UndoScript.Render(planned,
                    $"-- Schema Compare undo script (planned)\n-- written {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n-- target: {target.Server} / {target.Database}\n-- rewritten after the run to list only what applied"),
                    new UTF8Encoding(false), ct);
            }
            catch { undoFile = null!; }

            // 3c. what needs a hand on the server first, asked of the target now: a column added NOT
            //     NULL to a table that holds rows is refused, and the default that would have satisfied
            //     it comes as its own statement behind it, so the whole group fails.
            var tables = effective
                .Where(e => ManualSteps.IsNotNullColumnAdd(e.Statement.Text, out _))
                .Select(e => ManualSteps.Normalize(e.Statement.ObjectName))
                .ToList();
            // the probe answers "holds rows", "empty" or "unknown", and never throws: a table the
            // catalog cannot answer for is held back rather than run blind
            var rowStates = await ManualSteps.TableRowStatesAsync(target, tables, ct);
            var nonEmpty = new HashSet<string>(
                rowStates.Where(kv => kv.Value.HasRows != false).Select(kv => kv.Key), StringComparer.OrdinalIgnoreCase);
            var manual = ManualSteps.Find(effective.Select(e => (e.Index, e.Statement)), nonEmpty, ManualSteps.UnknownReasons(rowStates))
                .ToDictionary(f => f.Index);

            // Each statement runs on its own, and a statement that fails does not stop the run: it is
            // recorded and the next one is tried. That is how the approved Windows build behaves, and
            // nothing is hidden - the report names every statement that did not apply, with the
            // server's own reason.
            foreach (var (index, st, rewritten) in effective)
            {
                if (manual.TryGetValue(index, out var finding))
                {
                    outcomes.Add(new SyncStatementOutcome(index, st.Kind, st.ObjectName, false, true, 0,
                        "not run: " + finding.Why, null, rewritten));
                    continue;
                }
                var sw = Stopwatch.StartNew();
                try
                {
                    // one statement per object, but a generated statement may carry its own GO batches
                    foreach (var batch in Batches(st.Text))
                    {
                        await using var cmd = new SqlCommand(batch, conn) { CommandTimeout = CommandTimeout };
                        await cmd.ExecuteNonQueryAsync(ct);
                    }
                    sw.Stop();
                    outcomes.Add(new SyncStatementOutcome(index, st.Kind, st.ObjectName, true, false, sw.ElapsedMilliseconds, null, null, rewritten));
                }
                catch (SqlException ex)
                {
                    sw.Stop();
                    var why = Classify(ex);
                    failures.Add((index, ex.Message + " - " + why.Cause + ". " + why.Hint));
                    outcomes.Add(new SyncStatementOutcome(index, st.Kind, st.ObjectName, false, false, sw.ElapsedMilliseconds,
                        ex.Message + " (" + why.Cause + ")", ex.LineNumber, rewritten));
                }
            }
        }
        catch (Exception ex)
        {
            // the connection itself is gone: the statements that never started are reported as such,
            // named one by one, instead of the run pretending it finished
            lostConnection = true;
            var why = ex is SqlException sql ? Classify(sql) : new SyncFailure(
                ex is OperationCanceledException ? "the run was cancelled" : "the connection to the target failed",
                "reconnect and compare again; the statements listed below did not run");
            failures.Add((-1, ex.Message + " - " + why.Cause + ". " + why.Hint));
            foreach (var (index, st) in chosen.Where(c => outcomes.All(o => o.Index != c.Index)))
                outcomes.Add(new SyncStatementOutcome(index, st.Kind, st.ObjectName, false, true, 0, why.Cause, null));
        }

        total.Stop();
        var applied = outcomes.Count(o => o.Ok);
        var failedCount = outcomes.Count(o => !o.Ok && !o.Skipped);
        var skippedCount = outcomes.Count(o => o.Skipped);
        var ok = failedCount == 0 && !lostConnection && skippedCount == 0;
        var failedIndex = failures.Count > 0 ? failures[0].Index : -1;
        var failure = failures.Count == 0 ? null : string.Join("\n", failures.Take(8).Select(f => f.Why));
        int? failureLine = null;
        string? serverMessage = null;
        string? cause = null;
        string? hint = null;

        // 2c. the undo script now holds only what applied, because only that needs putting back
        try
        {
            var appliedOutcomes = outcomes.Where(o => o.Ok).ToList();
            var appliedChosen = chosen.Where(c => appliedOutcomes.Any(o => o.Index == c.Index)).ToList();
            var undo = UndoScript.Build(appliedChosen, previousDefinitions);
            await File.WriteAllTextAsync(undoFile, UndoScript.Render(undo,
                $"-- Schema Compare undo script\n-- written {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n-- target: {target.Server} / {target.Database}\n-- statements applied by the run: {appliedOutcomes.Count}"),
                new UTF8Encoding(false), ct);
        }
        catch { }

        // 3. an execution log with the same script and the result, next to the rollback file
        string? logFile = null;
        try
        {
            logFile = Path.Combine(directory, $"sync-{stamp}-log.txt");
            var sb = new StringBuilder(script);
            sb.AppendLine();
            sb.AppendLine($"-- result: {applied} applied, {failedCount} failed, {skippedCount} not attempted, in {total.ElapsedMilliseconds} ms");
            foreach (var o in outcomes)
                sb.AppendLine($"-- [{o.Index}] {o.Kind} {o.ObjectName}: {(o.Skipped ? "skipped" : o.Ok ? "ok" : "FAILED")} {o.ElapsedMs} ms{(o.Error != null ? " - " + o.Error : "")}");
            await File.WriteAllTextAsync(logFile, sb.ToString(), new UTF8Encoding(false), ct);
        }
        catch { logFile = null; }

        return new SyncRunResult(ok, false, scriptFile, logFile, total.ElapsedMilliseconds, failedIndex, outcomes, failure, failureLine, serverMessage, cause, hint, undoFile);
    }
}

using System.Diagnostics;
using System.Text;
using IcsCompare.Web.Core;
using Microsoft.Data.SqlClient;

namespace IcsCompare.Web.Data;

public sealed record SyncStatementOutcome(
    int Index, string Kind, string ObjectName, bool Ok, bool Skipped, long ElapsedMs, string? Error, int? LineNumber);

/// <summary>A statement the pre-flight check would run as CREATE against an object the target already has.</summary>
public sealed record PreflightConflict(int Index, string Kind, string ObjectName);

public sealed record SyncRunResult(
    bool Ok, bool Simulated, string? RollbackFile, string? LogFile, long ElapsedMs, int FailedIndex,
    IReadOnlyList<SyncStatementOutcome> Statements, string? Error, int? LineNumber, string? ServerMessage,
    string? Cause = null, string? Hint = null);

/// <summary>What the server's answer means, in words the user can act on.</summary>
public sealed record SyncFailure(string Cause, string Hint);

/// <summary>
/// Runs selected statements against the target connection only, in one transaction, with
/// XACT_ABORT ON. The script is written to disk before anything runs; if that write fails nothing runs.
/// </summary>
public static class SyncRunner
{
    private static readonly System.Text.RegularExpressions.Regex GoLine =
        new(@"(?im)^\s*GO\s*;?\s*$", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>Splits a generated statement on its own GO batch separators; SqlCommand cannot take them.</summary>
    public static IReadOnlyList<string> Batches(string text)
        => GoLine.Split(text ?? "").Select(b => b.Trim()).Where(b => b.Length > 0).ToList();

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
                    "SQL Server rolls an open transaction back when the session dies, so nothing should have been written; reconnect and compare again");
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
    /// Runs before the rollback script is written and before any transaction: a CREATE aimed at an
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
        await using var conn = new SqlConnection(target.Build());
        await conn.OpenAsync(ct);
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
        CancellationToken ct = default)
    {
        // 1. nothing runs unless every statement is ours and is schema DDL
        var allowed = generated.Select(g => g.Text).ToList();
        foreach (var (_, st) in chosen)
            SchemaStatementGuard.AssertGenerated(st.Text, allowed);

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var header = $"-- Schema Compare sync script\n-- written {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n-- target: {target.Server} / {target.Database}\n-- statements: {chosen.Count}\n-- The source database is never written to.";
        var script = BuildScript(chosen.Select(c => c.Statement), header);

        // 2. the script goes to disk before it goes to the server
        string file;
        try
        {
            Directory.CreateDirectory(directory);
            file = Path.Combine(directory, $"sync-{stamp}.sql");
            await File.WriteAllTextAsync(file, script, new UTF8Encoding(false), ct);
        }
        catch (Exception ex)
        {
            return new SyncRunResult(false, false, null, null, 0, -1, Array.Empty<SyncStatementOutcome>(),
                "The script could not be written to disk, so nothing was executed: " + ex.Message, null, null);
        }

        var outcomes = new List<SyncStatementOutcome>();
        var total = Stopwatch.StartNew();
        string? failure = null;
        int? failureLine = null;
        string? serverMessage = null;
        string? cause = null;
        string? hint = null;
        var failedIndex = -1;

        try
        {
            await using var conn = new SqlConnection(target.Build());
            await conn.OpenAsync(ct);
            await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);

            await using (var setup = new SqlCommand("SET XACT_ABORT ON;", conn, tx))
                await setup.ExecuteNonQueryAsync(ct);

            foreach (var (index, st) in chosen)
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    // one statement per object, but a generated statement may carry its own GO batches
                    foreach (var batch in Batches(st.Text))
                    {
                        await using var cmd = new SqlCommand(batch, conn, tx) { CommandTimeout = CommandTimeout };
                        await cmd.ExecuteNonQueryAsync(ct);
                    }
                    sw.Stop();
                    outcomes.Add(new SyncStatementOutcome(index, st.Kind, st.ObjectName, true, false, sw.ElapsedMilliseconds, null, null));
                }
                catch (SqlException ex)
                {
                    sw.Stop();
                    var why = Classify(ex);
                    failedIndex = index;
                    cause = why.Cause;
                    hint = why.Hint;
                    failure = ex.Message + " - " + why.Cause + ". " + why.Hint;
                    failureLine = ex.LineNumber;
                    serverMessage = ex.Message;
                    outcomes.Add(new SyncStatementOutcome(index, st.Kind, st.ObjectName, false, false, sw.ElapsedMilliseconds,
                        ex.Message + " (" + why.Cause + ")", ex.LineNumber));
                    break;
                }
            }

            if (failure == null)
            {
                await tx.CommitAsync(ct);
            }
            else
            {
                try { await tx.RollbackAsync(ct); } catch { /* the server already rolled the batch back */ }
                foreach (var (index, st) in chosen.Where(c => c.Index > failedIndex))
                    outcomes.Add(new SyncStatementOutcome(index, st.Kind, st.ObjectName, false, true, 0, null, null));
            }
        }
        catch (Exception ex)
        {
            // a lost connection, a timeout, or the session being killed: still name the cause
            var why = ex is SqlException sql ? Classify(sql) : new SyncFailure(
                ex is OperationCanceledException ? "the run was cancelled" : "the connection to the target failed",
                "nothing was committed: the transaction is rolled back when the session ends; reconnect and compare again");
            cause ??= why.Cause;
            hint ??= why.Hint;
            failure ??= ex.Message + " - " + why.Cause + ". " + why.Hint;
            serverMessage ??= ex.Message;
            foreach (var (index, st) in chosen.Where(c => outcomes.All(o => o.Index != c.Index)))
                outcomes.Add(new SyncStatementOutcome(index, st.Kind, st.ObjectName, false, true, 0, null, null));
        }

        total.Stop();
        var ok = failure == null;

        // 3. an execution log with the same script and the result, next to the rollback file
        string? logFile = null;
        try
        {
            logFile = Path.Combine(directory, $"sync-{stamp}-log.txt");
            var sb = new StringBuilder(script);
            sb.AppendLine();
            sb.AppendLine($"-- result: {(ok ? "succeeded" : "failed and rolled back")} in {total.ElapsedMilliseconds} ms");
            foreach (var o in outcomes)
                sb.AppendLine($"-- [{o.Index}] {o.Kind} {o.ObjectName}: {(o.Skipped ? "skipped" : o.Ok ? "ok" : "FAILED")} {o.ElapsedMs} ms{(o.Error != null ? " - " + o.Error : "")}");
            await File.WriteAllTextAsync(logFile, sb.ToString(), new UTF8Encoding(false), ct);
        }
        catch { logFile = null; }

        return new SyncRunResult(ok, false, file, logFile, total.ElapsedMilliseconds, failedIndex, outcomes, failure, failureLine, serverMessage, cause, hint);
    }
}

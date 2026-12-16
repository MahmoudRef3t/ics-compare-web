using System.Diagnostics;
using System.Text;
using IcsCompare.Web.Core;
using Microsoft.Data.SqlClient;

namespace IcsCompare.Web.Data;

public sealed record SyncStatementOutcome(
    int Index, string Kind, string ObjectName, bool Ok, bool Skipped, long ElapsedMs, string? Error, int? LineNumber);

public sealed record SyncRunResult(
    bool Ok, bool Simulated, string? RollbackFile, string? LogFile, long ElapsedMs, int FailedIndex,
    IReadOnlyList<SyncStatementOutcome> Statements, string? Error, int? LineNumber, string? ServerMessage);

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
                        await using var cmd = new SqlCommand(batch, conn, tx) { CommandTimeout = 120 };
                        await cmd.ExecuteNonQueryAsync(ct);
                    }
                    sw.Stop();
                    outcomes.Add(new SyncStatementOutcome(index, st.Kind, st.ObjectName, true, false, sw.ElapsedMilliseconds, null, null));
                }
                catch (SqlException ex)
                {
                    sw.Stop();
                    failedIndex = index;
                    failure = ex.Message;
                    failureLine = ex.LineNumber;
                    serverMessage = ex.Message;
                    outcomes.Add(new SyncStatementOutcome(index, st.Kind, st.ObjectName, false, false, sw.ElapsedMilliseconds, ex.Message, ex.LineNumber));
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
            failure ??= ex.Message;
            serverMessage ??= ex.Message;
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

        return new SyncRunResult(ok, false, file, logFile, total.ElapsedMilliseconds, failedIndex, outcomes, failure, failureLine, serverMessage);
    }
}

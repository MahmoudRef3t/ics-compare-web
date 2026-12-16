using System.Collections.Concurrent;
using IcsCompare.Web.Core;
using IcsCompare.Web.Data;

namespace IcsCompare.Web.Services;

/// <summary>
/// One comparison, held in memory for the life of the session.
/// Connection details are not kept: they are used to open the readers and dropped when the read ends.
/// </summary>
public sealed class CompareJob
{
    public required string Id { get; init; }
    public required string SourceLabel { get; init; }
    public required string TargetLabel { get; init; }
    public DateTime StartedUtc { get; } = DateTime.UtcNow;

    public volatile string Phase = "connecting";
    public volatile int SourceRead, SourceTotal, SourceFailed;
    public volatile int TargetRead, TargetTotal, TargetFailed;
    public string? CurrentSource, CurrentTarget;
    public Dictionary<ObjectKind, int> SourceKinds = new();
    public Dictionary<ObjectKind, int> TargetKinds = new();
    public string? Error;
    public DatabaseSnapshot? Source;
    public DatabaseSnapshot? Target;
    public ComparisonResult? Result;
    public long ReadMs, CompareMs;
    public bool IsDemo;
    /// <summary>The connections this comparison used, kept in memory only so the plan can ask the
    /// target what it holds (row counts for a NOT NULL column, for instance). Never written to disk.</summary>
    public Data.ConnectionRequest? SourceRequest;
    public Data.ConnectionRequest? TargetRequest;
    public bool Done => Phase is "done" or "error";
}

public sealed class ComparisonJobs
{
    private readonly ConcurrentDictionary<string, CompareJob> _jobs = new();
    private readonly ILogger<ComparisonJobs> _log;

    public ComparisonJobs(ILogger<ComparisonJobs> log) => _log = log;

    public CompareJob Create(string sourceLabel, string targetLabel)
    {
        var job = new CompareJob { Id = Guid.NewGuid().ToString("N"), SourceLabel = sourceLabel, TargetLabel = targetLabel };
        _jobs[job.Id] = job;
        return job;
    }

    public CompareJob? Get(string? id) => id != null && _jobs.TryGetValue(id, out var j) ? j : null;

    public async Task StartAsync(CompareJob job, ConnectionRequest source, ConnectionRequest target, ReadOptions options)
    {
        var progress = new Progress<ReadProgress>(p =>
        {
            if (p.Side == "source")
            {
                job.SourceRead = p.Read; job.SourceTotal = p.Total; job.SourceFailed = p.Failed;
                job.CurrentSource = p.Phase;
                job.SourceKinds = new Dictionary<ObjectKind, int>(p.ByKind);
            }
            else
            {
                job.TargetRead = p.Read; job.TargetTotal = p.Total; job.TargetFailed = p.Failed;
                job.CurrentTarget = p.Phase;
                job.TargetKinds = new Dictionary<ObjectKind, int>(p.ByKind);
            }
            if (job.Phase is "connecting" or "counts") job.Phase = "reading";
        });

        try
        {
            var reader = new SchemaReader(options);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var srcTask = reader.ReadAsync(source.Build(), "source", progress, CancellationToken.None);
            var tgtTask = reader.ReadAsync(target.Build(), "target", progress, CancellationToken.None);
            await Task.WhenAll(srcTask, tgtTask);
            job.Source = await srcTask;
            job.Target = await tgtTask;
            job.ReadMs = sw.ElapsedMilliseconds;

            job.Phase = "comparing";
            job.Result = SchemaComparer.Compare(job.Source, job.Target);
            job.CompareMs = job.Result.CompareMs;
            job.Phase = "done";
            _log.LogInformation("Comparison {Id} finished: {Objects} objects, {Different} different",
                job.Id, job.Result.Objects.Count, job.Result.Counts.Different);
        }
        catch (Exception ex)
        {
            job.Error = ex.Message;
            job.Phase = "error";
            _log.LogWarning("Comparison {Id} failed: {Message}", job.Id, ex.Message);
        }
    }
}

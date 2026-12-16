using IcsCompare.Web.Core;
using IcsCompare.Web.Data;
using IcsCompare.Web.Services;
using Microsoft.AspNetCore.Mvc;

namespace IcsCompare.Web.Controllers;

public sealed class CompareController : Controller
{
    private readonly ComparisonJobs _jobs;
    private readonly CredentialStore _credentials;

    public CompareController(ComparisonJobs jobs, CredentialStore credentials)
    {
        _jobs = jobs;
        _credentials = credentials;
    }

    /// <summary>What the page may know about the remembered connection. The password itself never leaves the server.</summary>
    [HttpGet("api/connection")]
    public IActionResult Connection()
    {
        var state = _credentials.Read();
        return Json(new
        {
            server = state.Server,
            auth = state.Auth,
            user = state.UserName,
            hasPassword = state.HasPassword,
            protection = state.Protection,
            stored = _credentials.Load() != null
        });
    }

    [HttpPost("api/connection/forget")]
    public IActionResult Forget()
    {
        _credentials.Clear();
        return Json(new { ok = true });
    }

    [HttpPost("api/databases")]
    public async Task<IActionResult> Databases([FromBody] ConnectionRequest request)
    {
        try
        {
            var resolved = Resolve(request);
            var list = await ServerProbe.ListDatabasesAsync(resolved.Build(), request.IncludeSystem);
            if (request.Remember) SaveRemembered(request, resolved);
            return Json(new { ok = true, databases = list, protection = _credentials.Protection });
        }
        catch (Exception ex)
        {
            return Json(new { ok = false, error = SqlErrors.Map(ex), exception = ex.GetType().Name });
        }
    }

    /// <summary>The page sends a marker instead of the password when one is remembered.</summary>
    private ConnectionRequest Resolve(ConnectionRequest request)
    {
        if (request.Password != StoredMarker) return request;
        var stored = _credentials.Load();
        if (stored == null) return request;
        request.Password = stored.Password;
        if (string.IsNullOrWhiteSpace(request.UserName)) request.UserName = stored.UserName;
        if (string.IsNullOrWhiteSpace(request.Server)) request.Server = stored.Server;
        return request;
    }

    private void SaveRemembered(ConnectionRequest request, ConnectionRequest resolved)
    {
        _credentials.Save(new StoredConnection
        {
            Server = request.Server.Trim(),
            Auth = request.UseWindowsAuth ? "windows" : "sql",
            UserName = request.UserName.Trim(),
            Password = request.UseWindowsAuth ? "" : resolved.Password
        });
    }

    public const string StoredMarker = "__stored__";

    [HttpGet("/")]
    public IActionResult Index() => View();

    [HttpPost("api/test")]
    public async Task<IActionResult> Test([FromBody] ConnectionRequest request)
    {
        try
        {
            var info = await ServerProbe.ProbeAsync(Resolve(request).Build());
            return Json(new
            {
                ok = true,
                version = info.Version,
                majorVersion = info.MajorVersion,
                database = info.Database,
                collation = info.Collation,
                edition = info.Edition
            });
        }
        catch (Exception ex)
        {
            return Json(new { ok = false, error = SqlErrors.Map(ex), exception = ex.GetType().Name });
        }
    }

    [HttpPost("api/compare")]
    public IActionResult Compare([FromBody] CompareRequest request)
    {
        if (request.Source == null || request.Target == null)
            return Json(new { ok = false, error = "Both databases are required." });

        request.Source = Resolve(request.Source);
        request.Target = Resolve(request.Target);
        var job = _jobs.Create(request.Source.Describe(), request.Target.Describe());
        var options = new ReadOptions
        {
            BatchSize = Math.Clamp(request.BatchSize, 10, 500),
            MaxParallel = Math.Clamp(request.MaxParallel, 1, 8),
            IgnoreFormatting = request.IgnoreFormatting
        };
        _ = Task.Run(() => _jobs.StartAsync(job, request.Source, request.Target, options));
        return Json(new { ok = true, jobId = job.Id });
    }

    [HttpPost("api/demo")]
    public IActionResult Demo(bool freeze = false)
    {
        if (Environment.GetEnvironmentVariable("ICSCMPARE_DEMO") != "1") return NotFound();
        var (source, target) = DemoData.Build();
        var job = _jobs.Create(source.Server + " / " + source.Database, target.Server + " / " + target.Database);
        job.Source = source;
        job.Target = target;
        job.Phase = "reading";
        job.SourceTotal = source.Objects.Count;
        job.TargetTotal = target.Objects.Count;
        if (freeze)
        {
            job.SourceRead = source.Objects.Count * 4 / 10;
            job.TargetRead = target.Objects.Count * 4 / 10;
            job.SourceKinds = source.Objects.Values.GroupBy(o => o.Kind).ToDictionary(g => g.Key, g => g.Count() * 4 / 10);
            job.TargetKinds = target.Objects.Values.GroupBy(o => o.Kind).ToDictionary(g => g.Key, g => g.Count() * 4 / 10);
            return Json(new { ok = true, jobId = job.Id, demo = true });
        }
        job.SourceRead = source.Objects.Count;
        job.TargetRead = target.Objects.Count;
        job.ReadMs = source.Stats.ReadPhaseMs;
        job.Result = SchemaComparer.Compare(source, target);
        job.CompareMs = job.Result.CompareMs;
        job.Phase = "done";
        return Json(new { ok = true, jobId = job.Id, demo = true });
    }

    [HttpGet("api/progress/{id}")]
    public IActionResult Progress(string id)
    {
        var job = _jobs.Get(id);
        if (job == null) return NotFound();
        return Json(new
        {
            phase = job.Phase,
            error = job.Error,
            source = new { label = job.SourceLabel, read = job.SourceRead, total = job.SourceTotal, failed = job.SourceFailed, current = job.CurrentSource, kinds = job.SourceKinds.Select(kv => new { kind = kv.Key.ToString(), read = kv.Value }) },
            target = new { label = job.TargetLabel, read = job.TargetRead, total = job.TargetTotal, failed = job.TargetFailed, current = job.CurrentTarget, kinds = job.TargetKinds.Select(kv => new { kind = kv.Key.ToString(), read = kv.Value }) },
            readMs = job.ReadMs,
            compareMs = job.CompareMs
        });
    }

    [HttpGet("api/summary/{id}")]
    public IActionResult Summary(string id)
    {
        var job = _jobs.Get(id);
        if (job?.Result == null) return NotFound();
        var r = job.Result;
        return Json(new
        {
            counts = new { same = r.Counts.Same, different = r.Counts.Different, onlySource = r.Counts.OnlyInSource, onlyTarget = r.Counts.OnlyInTarget, failed = r.Counts.Failed, total = r.Counts.Total },
            kinds = Enum.GetValues<ObjectKind>().Select(k =>
            {
                var c = r.For(k);
                return new { kind = k.ToString(), total = job.Source!.CountOf(k) + 0, same = c.Same, different = c.Different, onlySource = c.OnlyInSource, onlyTarget = c.OnlyInTarget, failed = c.Failed, count = job.Source.CountOf(k) };
            }),
            readMs = job.ReadMs,
            compareMs = job.CompareMs
        });
    }

    [HttpGet("api/objects/{id}")]
    public IActionResult Objects(string id, string? kind, string? status, string? q)
    {
        var job = _jobs.Get(id);
        if (job?.Result == null) return NotFound();

        IEnumerable<ObjectDiff> items = job.Result.Objects;
        if (!string.IsNullOrWhiteSpace(kind) && Enum.TryParse<ObjectKind>(kind, true, out var k))
            items = items.Where(o => o.Kind == k);
        if (!string.IsNullOrWhiteSpace(status) && status != "all")
        {
            var wanted = status switch
            {
                "different" => DiffStatus.Different,
                "same" => DiffStatus.Same,
                "onlysource" => DiffStatus.OnlyInSource,
                "onlytarget" => DiffStatus.OnlyInTarget,
                _ => DiffStatus.Failed
            };
            items = items.Where(o => o.Status == wanted);
        }
        if (!string.IsNullOrWhiteSpace(q))
            items = items.Where(o => o.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || o.Schema.Contains(q, StringComparison.OrdinalIgnoreCase));

        var list = items.Take(2000).Select(o => new
        {
            key = o.Key,
            kind = o.Kind.ToString(),
            schema = o.Schema,
            name = o.Name,
            status = StatusWord(o.Status),
            summary = o.Summary
        });
        return Json(new { count = items.Count(), items = list });
    }

    [HttpGet("api/object/{id}")]
    public IActionResult Object(string id, string key, bool all = false)
    {
        var job = _jobs.Get(id);
        if (job?.Result == null) return NotFound();
        var d = job.Result.Objects.FirstOrDefault(o => o.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (d == null) return NotFound();

        var code = d.Kind is ObjectKind.Procedure or ObjectKind.View or ObjectKind.Function or ObjectKind.Trigger;
        object payload;
        if (code)
        {
            var src = job.Source!.Objects.TryGetValue(d.Key, out var s) ? s.Normalized : null;
            var tgt = job.Target!.Objects.TryGetValue(d.Key, out var t) ? t.Normalized : null;
            var lines = TextDiff.Compute(src, tgt, !all).Select(l => new
            {
                sourceLine = l.SourceLine, targetLine = l.TargetLine,
                source = l.SourceHighlight ?? System.Net.WebUtility.HtmlEncode(l.SourceText ?? ""),
                target = l.TargetHighlight ?? System.Net.WebUtility.HtmlEncode(l.TargetText ?? ""),
                status = l.Status.ToString().ToLowerInvariant(),
                gap = l.IsGap, gapCount = l.GapCount
            });
            payload = new { kind = d.Kind.ToString(), name = d.DisplayName, status = StatusWord(d.Status), summary = d.Summary, code = true, lines, error = d.ErrorSource ?? d.ErrorTarget };
        }
        else
        {
            var groups = d.Facets
                .GroupBy(f => f.Group)
                .Select(g => new
                {
                    group = g.Key,
                    rows = g.Select(f => new { name = f.Name, source = f.SourceText, target = f.TargetText, status = f.Status.ToString().ToLowerInvariant() })
                });
            payload = new { kind = d.Kind.ToString(), name = d.DisplayName, status = StatusWord(d.Status), summary = d.Summary, code = false, groups, error = d.ErrorSource ?? d.ErrorTarget };
        }
        return Json(payload);
    }

    [HttpGet("api/script/{id}")]
    public IActionResult Script(string id, bool destructive = false, string? only = null)
    {
        var job = _jobs.Get(id);
        if (job?.Result == null) return NotFound();
        var options = new ScriptOptions
        {
            IncludeDestructive = destructive,
            TargetSupportsCreateOrAlter = (job.Target?.MajorVersion ?? 16) >= 13,
            OnlyKeys = string.IsNullOrWhiteSpace(only) ? null : only.Split(',').ToHashSet(StringComparer.OrdinalIgnoreCase)
        };
        var script = ScriptGenerator.Generate(job.Result, options);
        return Json(new
        {
            count = script.Count,
            destructiveExcluded = script.DestructiveExcluded.Count,
            destructiveExcludedByKind = script.DestructiveExcluded.GroupBy(s => s.Kind).Select(g => new { kind = g.Key, count = g.Count() }),
            warnings = script.Warnings,
            groups = SyncScript.Groups.Select(g => new
            {
                group = g,
                statements = script.Statements.Where(s => s.Group == g).Select(s => new { text = s.Text, objectName = s.ObjectName, kind = s.Kind, note = s.Note })
            }),
            all = string.Join("\n\n", SyncScript.Groups.SelectMany(g => script.Statements.Where(s => s.Group == g).Select(s => s.Text)))
        });
    }

    private static string StatusWord(DiffStatus s) => s switch
    {
        DiffStatus.Same => "same",
        DiffStatus.Different => "different",
        DiffStatus.OnlyInSource => "onlysource",
        DiffStatus.OnlyInTarget => "onlytarget",
        _ => "failed"
    };
}

public sealed class CompareRequest
{
    public ConnectionRequest? Source { get; set; }
    public ConnectionRequest? Target { get; set; }
    public int BatchSize { get; set; } = 100;
    public int MaxParallel { get; set; } = 4;
    public bool IgnoreFormatting { get; set; } = true;
}

using IcsCompare.Web.Core;
using IcsCompare.Web.Data;
using IcsCompare.Web.Services;
using Microsoft.AspNetCore.Mvc;

namespace IcsCompare.Web.Controllers;

public sealed class CompareController : Controller
{
    private readonly ComparisonJobs _jobs;
    private readonly CredentialStore _credentials;
    private readonly ConnectionProfiles _profiles;
    private readonly IWebHostEnvironment _env;
    private readonly ILogger<CompareController> _log;

    public CompareController(ComparisonJobs jobs, CredentialStore credentials, ConnectionProfiles profiles,
        IWebHostEnvironment env, ILogger<CompareController> log)
    {
        _jobs = jobs;
        _credentials = credentials;
        _profiles = profiles;
        _env = env;
        _log = log;
    }

    /// <summary>
    /// What the page may know about the remembered connection: which server, login and database each
    /// side was left on, when each database was last compared, and whether a password is saved. The
    /// password itself never leaves the server.
    /// </summary>
    [HttpGet("api/connection")]
    public IActionResult Connection()
    {
        var state = _credentials.Read();
        var profiles = _profiles.Read();
        return Json(new
        {
            hasSource = state.HasSource,
            hasTarget = state.HasTarget,
            protection = state.Protection,
            writable = state.Writable,
            folder = state.Folder,
            source = profiles.Source,
            target = profiles.Target,
            compared = profiles.Compared
        });
    }

    /// <summary>Remembers one side of the picker: server, login, auth mode and the database it was left on.</summary>
    [HttpPost("api/profile")]
    public IActionResult Profile([FromBody] ProfileRequest request)
    {
        var side = request.Side == "tgt" ? "tgt" : "src";
        var saved = _profiles.SaveSide(side, new SideProfile(
            request.Server ?? "", request.Auth ?? "sql", request.User ?? "", request.Database ?? ""));
        return Json(new { ok = saved });
    }

    /// <summary>
    /// The size of each database, in megabytes, for the rows of the picker. Read after the list is on
    /// screen so the list never waits for it.
    /// </summary>
    [HttpPost("api/database-sizes")]
    public async Task<IActionResult> DatabaseSizes([FromBody] ConnectionRequest request)
    {
        try
        {
            // sizes are read from the server, not from a chosen database: master is the catalog the
            // list itself comes from, and a call that names no database still answers
            if (string.IsNullOrWhiteSpace(request.Database)) request.Database = "master";
            var resolved = Resolve(request);
            var problem = resolved.FirstProblem(true);
            if (problem != null) return Json(new { ok = false, error = new { field = problem.Field, message = problem.Message } });
            var list = await ServerProbe.ListDatabasesAsync(resolved.Build());
            var sizes = await ServerProbe.SizesAsync(resolved.Build(), list.Select(d => d.Name));
            return Json(new { ok = true, sizes });
        }
        catch (CardIncompleteException mf)
        {
            return Json(new { ok = false, error = new { field = mf.Field, message = mf.Message } });
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Reading database sizes failed for {Server}", request.Server);
            return Json(new { ok = false, error = SqlErrors.Map(ex) });
        }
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
            var problem = resolved.FirstProblem(true);
            if (problem != null) return Json(new { ok = false, error = new { field = problem.Field, message = problem.Message } });
            // The password is written the moment Connect is pressed, not after a successful probe:
            // what he ticked has to be true whatever the server answers, and a save that fails has
            // to be visible on this screen rather than silently dropped.
            var save = request.Remember ? SaveRemembered(request, resolved) : new SaveResult(true, null);
            var list = await ServerProbe.ListDatabasesAsync(resolved.Build());
            var info = await ServerProbe.ProbeAsync(resolved.Build());
            // the connection worked, so this is the server and login to open the picker on next time
            _profiles.SaveSide(request.Side == "tgt" ? "tgt" : "src", new SideProfile(
                resolved.Server, request.UseWindowsAuth ? "windows" : "sql", resolved.UserName,
                string.Equals(resolved.Database, "master", StringComparison.OrdinalIgnoreCase) ? "" : resolved.Database));
            return Json(new
            {
                ok = true,
                databases = list,
                protection = _credentials.Protection,
                savedPassword = save.Ok && request.Remember && !request.UseWindowsAuth && resolved.Password.Length > 0,
                saveError = save.Error,
                version = info.Version,
                major = info.MajorVersion,
                edition = info.Edition
            });
        }
        catch (CardIncompleteException mf)
        {
            return Json(new { ok = false, error = new { field = mf.Field, message = mf.Message } });
        }
        catch (Exception ex)
        {
            // the technical detail stays in the server log; the screen gets a sentence a person can act on
            _log.LogWarning(ex, "Listing databases failed for {Server}", request.Server);
            return Json(new { ok = false, error = SqlErrors.Map(ex) });
        }
    }

    /// <summary>
    /// The page sends a marker instead of the password when one is remembered. The marker names the
    /// side it belongs to, because the target usually borrows the source's saved password.
    /// </summary>
    private ConnectionRequest Resolve(ConnectionRequest request)
    {
        if (request.Password != StoredMarker) return request;
        var side = string.IsNullOrEmpty(request.PasswordSide) ? request.Side : request.PasswordSide;
        var saved = _credentials.Load(side == "tgt" ? "tgt" : "src");
        if (saved != null) request.Password = saved;
        return request;
    }

    /// <summary>Only the password is remembered. Nothing about the connection is written down.</summary>
    private SaveResult SaveRemembered(ConnectionRequest request, ConnectionRequest resolved)
    {
        if (!request.Remember) return new SaveResult(true, null);
        if (request.UseWindowsAuth) return new SaveResult(true, null);
        if (string.IsNullOrEmpty(resolved.Password) || resolved.Password == StoredMarker) return new SaveResult(true, null);
        return _credentials.Save(request.Side, resolved.Password);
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
        // both databases have now been compared, which is what puts them at the top of the picker
        _profiles.MarkCompared(request.Source.Server, request.Source.Database);
        _profiles.MarkCompared(request.Target.Server, request.Target.Database);
        _profiles.SaveSide("src", new SideProfile(request.Source.Server,
            request.Source.UseWindowsAuth ? "windows" : "sql", request.Source.UserName, request.Source.Database));
        _profiles.SaveSide("tgt", new SideProfile(request.Target.Server,
            request.Target.UseWindowsAuth ? "windows" : "sql", request.Target.UserName, request.Target.Database));
        var job = _jobs.Create(request.Source.Describe(), request.Target.Describe());
        job.SourceRequest = request.Source;
        job.TargetRequest = request.Target;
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
    public IActionResult Demo(bool freeze = false, bool seed = false)
    {
        if (Environment.GetEnvironmentVariable("ICSCMPARE_DEMO") != "1") return NotFound();
        // demo only: put a credential in the real store so the "saved password" state can be shown
        if (seed)
        {
            // demo only: a saved password so the checkbox and the "saved password in use" state can be shown
            _credentials.Save("src", "demo-only-not-a-real-password");
            _credentials.Save("tgt", "demo-only-not-a-real-password");
        }
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var (source, target) = DemoData.Build();
        var buildMs = clock.ElapsedMilliseconds;
        var job = _jobs.Create(source.Server + " / " + source.Database, target.Server + " / " + target.Database);
        job.IsDemo = true;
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
        // the sample read took as long as building it actually took, not a made-up number
        job.ReadMs = buildMs;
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
            compareMs = job.CompareMs,
            machine = Environment.MachineName
        });
    }

    [HttpGet("api/summary/{id}")]
    public IActionResult Summary(string id)
    {
        var job = _jobs.Get(id);
        if (job?.Result == null) return NotFound();
        var r = job.Result;
        // objects first, then the changes inside them. The headline counts objects; this is the only
        // number that counts changes, and it is labelled as changes wherever it is shown.
        var (changedObjects, changes) = ChangeCount.Totals(r.Objects);
        return Json(new
        {
            // changed is the headline number the screen shows, worked out once on the server so the
            // page can never add up a different total of its own
            counts = new { changed = r.Counts.Changed, same = r.Counts.Same, different = r.Counts.Different, formattingOnly = r.Counts.FormattingOnly, onlySource = r.Counts.OnlyInSource, onlyTarget = r.Counts.OnlyInTarget, failed = r.Counts.Failed, total = r.Counts.Total },
            changes = new { objects = changedObjects, count = changes },
            kinds = Enum.GetValues<ObjectKind>().Select(k =>
            {
                var c = r.For(k);
                return new { kind = k.ToString(), total = job.Source!.CountOf(k) + 0, same = c.Same, different = c.Different, formattingOnly = c.FormattingOnly, onlySource = c.OnlyInSource, onlyTarget = c.OnlyInTarget, failed = c.Failed, count = job.Source.CountOf(k) };
            }),
            readMs = job.ReadMs,
            compareMs = job.CompareMs,
            machine = Environment.MachineName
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
            // "differences" is the default view: everything that is not the same, including the
            // objects the reader could not open. "all" is the one that also lists the same ones.
            if (status == "differences")
            {
                items = items.Where(o => o.Status is DiffStatus.Different or DiffStatus.OnlyInSource
                                              or DiffStatus.OnlyInTarget or DiffStatus.Failed);
            }
            else
            {
                var wanted = status switch
                {
                    "different" => DiffStatus.Different,
                    "same" => DiffStatus.Same,
                    "onlysource" => DiffStatus.OnlyInSource,
                    "onlytarget" => DiffStatus.OnlyInTarget,
                    "formatting" => DiffStatus.FormattingOnly,
                    _ => DiffStatus.Failed
                };
                items = items.Where(o => o.Status == wanted);
            }
        }
        if (!string.IsNullOrWhiteSpace(q))
            items = items.Where(o => o.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || o.Schema.Contains(q, StringComparison.OrdinalIgnoreCase));

        var list = items.Take(2000).Select(o =>
        {
            var (plus, minus) = Counts(o);
            return new
            {
                key = o.Key,
                kind = o.Kind.ToString(),
                schema = o.Schema,
                name = o.Name,
                status = StatusWord(o.Status),
                summary = o.Summary,
                // a failed read is never silent: the reader's own reason travels with the row
                error = o.ErrorSource ?? o.ErrorTarget,
                errorSource = o.ErrorSource,
                errorTarget = o.ErrorTarget,
                plus,
                minus,
                // how much changed inside this one object, with its unit, for the row's own count
                changes = ChangeCount.Of(o),
                unit = ChangeCount.Unit(o)
            };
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
            // a formatting-only pair shows its real text on both sides: the layout is the only thing
            // that differs, and hiding it would make the panes look identical for no reason
            var layoutOnly = d.Status == DiffStatus.FormattingOnly;
            var src = job.Source!.Objects.TryGetValue(d.Key, out var s) ? (layoutOnly ? s.Exact : s.Normalized) : null;
            var tgt = job.Target!.Objects.TryGetValue(d.Key, out var t) ? (layoutOnly ? t.Exact : t.Normalized) : null;
            var lines = TextDiff.Compute(src, tgt, !all).Select(l => new
            {
                sourceLine = l.SourceLine, targetLine = l.TargetLine,
                source = l.SourceHighlight ?? System.Net.WebUtility.HtmlEncode(l.SourceText ?? ""),
                target = l.TargetHighlight ?? System.Net.WebUtility.HtmlEncode(l.TargetText ?? ""),
                sourceText = l.SourceText, targetText = l.TargetText,
                status = l.Status.ToString().ToLowerInvariant(),
                gap = l.IsGap, gapCount = l.GapCount
            });
            payload = new { kind = d.Kind.ToString(), name = d.DisplayName, status = StatusWord(d.Status), summary = d.Summary, code = true, lines, error = d.ErrorSource ?? d.ErrorTarget, errorSource = d.ErrorSource, errorTarget = d.ErrorTarget };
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
            // the count of columns is what the bar above the panes names for a table
            var columns = d.Facets.Count(f => string.Equals(f.Group, "Columns", StringComparison.OrdinalIgnoreCase));
            payload = new { kind = d.Kind.ToString(), name = d.DisplayName, status = StatusWord(d.Status), summary = d.Summary, code = false, columns, groups, error = d.ErrorSource ?? d.ErrorTarget, errorSource = d.ErrorSource, errorTarget = d.ErrorTarget };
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

    // ---- sync stage -------------------------------------------------------------------------
    public sealed record SyncExecuteRequest(ConnectionRequest? Target, int[]? Indices, bool SimulateFailure = false);

    /// <summary>Nothing is written and no transaction is opened: the objects are named for the user.</summary>
    private JsonResult Refused(IReadOnlyList<PreflightConflict> conflicts)
        => Json(new
        {
            ok = false,
            refused = true,
            error = "Refused before running: " + conflicts.Count +
                    (conflicts.Count == 1 ? " statement would create an object" : " statements would create objects") +
                    " that already exist on the target: " +
                    string.Join(", ", conflicts.Select(c => c.ObjectName)) +
                    ". Nothing was written and no transaction was opened.",
            conflicts = conflicts.Select(c => new { index = c.Index, kind = c.Kind, objectName = c.ObjectName })
        });

    private (List<ScriptStatement> Ordered, SyncScript Script)? SyncFor(CompareJob? job)
    {
        if (job?.Result == null) return null;
        var options = new ScriptOptions
        {
            IncludeDestructive = true
        };
        var script = ScriptGenerator.Generate(job.Result, options);
        var ordered = SyncScript.Groups
            .SelectMany(g => script.Statements.Where(s => s.Group == g))
            .ToList();
        return (ordered, script);
    }

    /// <summary>
    /// What the target held before the run, keyed by object name. An ALTER is undone with this: the
    /// statement says what the object should become, not what it was.
    /// </summary>
    private static IReadOnlyDictionary<string, string?> PreviousDefinitions(CompareJob? job)
    {
        var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var snapshot = job?.Result?.Target ?? job?.Target;
        if (snapshot?.Objects == null) return map;
        foreach (var o in snapshot.Objects.Values)
            map[o.DisplayName] = o.Definition;
        return map;
    }

    [HttpGet("api/sync/{id}")]
    public async Task<IActionResult> Sync(string id)
    {
        var job = _jobs.Get(id);
        var found = SyncFor(job);
        if (found == null) return NotFound();
        var (ordered, script) = found.Value;

        // what cannot be run as generated is decided here, before the run, by asking the target which
        // tables hold rows. Without a reachable target nothing is marked, and the runner asks again
        // at execution time - the check is never skipped, only deferred.
        var manual = new Dictionary<int, string>();
        if (job?.TargetRequest != null && !job.IsDemo)
        {
            try
            {
                var tables = ordered
                    .Where(st => ManualSteps.IsNotNullColumnAdd(st.Text, out _))
                    .Select(st => ManualSteps.Normalize(st.ObjectName))
                    .ToList();
                var rowStates = await ManualSteps.TableRowStatesAsync(job.TargetRequest, tables);
                var nonEmpty = new HashSet<string>(
                    rowStates.Where(kv => kv.Value.HasRows != false).Select(kv => kv.Key), StringComparer.OrdinalIgnoreCase);
                foreach (var f in ManualSteps.Find(ordered.Select((st, i) => (i, st)), nonEmpty, ManualSteps.UnknownReasons(rowStates)))
                    manual[f.Index] = f.Why;
            }
            catch { }
        }
        return Json(new
        {
            count = ordered.Count,
            destructive = ordered.Count(s => s.Destructive),
            warnings = script.Warnings,
            statements = ordered.Select((s, i) => new
            {
                index = i,
                group = s.Group,
                kind = s.Kind,
                objectName = s.ObjectName,
                destructive = s.Destructive,
                note = s.Note,
                manual = manual.ContainsKey(i),
                manualWhy = manual.TryGetValue(i, out var why) ? why : null,
                text = s.Text
            }),
            all = SyncRunner.BuildScript(ordered, "-- Schema Compare sync script")
        });
    }

    [HttpPost("api/sync/{id}/execute")]
    public async Task<IActionResult> SyncExecute(string id, [FromBody] SyncExecuteRequest request)
    {
        var job = _jobs.Get(id);
        var found = SyncFor(job);
        if (found == null) return NotFound();
        var (ordered, _) = found.Value;

        var indices = (request.Indices ?? Array.Empty<int>()).Distinct().OrderBy(i => i).ToList();
        if (indices.Count == 0)
            return Json(new { ok = false, error = "Select at least one statement to run." });
        if (indices.Any(i => i < 0 || i >= ordered.Count))
            return Json(new { ok = false, error = "That statement is not part of this comparison." });

        var chosen = indices.Select(i => (Index: i, Statement: ordered[i])).ToList();
        var directory = SyncRunner.RollbackDirectory();

        if (job!.IsDemo)
        {
            // the same pre-flight the real run does, against the target snapshot the comparison read
            var demoExisting = new HashSet<string>(
                job.Result.Target.Objects.Values.Select(o => o.Schema + "." + o.Name), StringComparer.OrdinalIgnoreCase);
            var demoConflicts = SyncRunner.Conflicts(
                chosen.Where(c => SchemaStatementGuard.FirstVerb(c.Statement.Text) == "CREATE"), demoExisting);
            if (demoConflicts.Count > 0) return Refused(demoConflicts);

            // demo mode has no server to write to: the script file is real, the execution is not
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var text = SyncRunner.BuildScript(chosen.Select(c => c.Statement),
                $"-- Schema Compare sync script (SAMPLE RUN, nothing was executed)\n-- target: {job.TargetLabel}\n-- statements: {chosen.Count}");
            string path;
            try
            {
                Directory.CreateDirectory(directory);
                path = Path.Combine(directory, $"sync-{stamp}.sql");
                await System.IO.File.WriteAllTextAsync(path, text);
            }
            catch (Exception ex)
            {
                return Json(new { ok = false, error = "The script could not be written to disk, so nothing was executed: " + ex.Message });
            }
            var rnd = new Random(7);
            var failAt = request.SimulateFailure && chosen.Count > 2 ? chosen[2].Index : -1;
            var outs = new List<SyncStatementOutcome>();
            foreach (var c in chosen)
            {
                if (c.Index == failAt)
                {
                    outs.Add(new SyncStatementOutcome(c.Index, c.Statement.Kind, c.Statement.ObjectName, false, false, 41,
                        "Simulated failure for the sample run: the server refused this statement, and the run carried on with the next one.", 6));
                    continue;
                }
                outs.Add(new SyncStatementOutcome(c.Index, c.Statement.Kind, c.Statement.ObjectName, true, false, rnd.Next(6, 90), null, null));
            }
            // the undo file is real in the sample run too: it is built from the same statements
            var undoPath = Path.Combine(directory, $"undo-{stamp}.sql");
            try
            {
                var appliedOuts = outs.Where(o => o.Ok).ToList();
                var appliedChosen = chosen.Where(c => appliedOuts.Any(o => o.Index == c.Index)).ToList();
                await System.IO.File.WriteAllTextAsync(undoPath, UndoScript.Render(
                    UndoScript.Build(appliedChosen, PreviousDefinitions(job)),
                    $"-- Schema Compare undo script (SAMPLE RUN, nothing was executed)\n-- written {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n-- target: {job.TargetLabel}\n-- statements applied by the run: {appliedOuts.Count}"));
            }
            catch { undoPath = null!; }

            var log = new System.Text.StringBuilder();
            log.AppendLine("-- Schema Compare execution log (SAMPLE RUN, nothing was executed)");
            log.AppendLine("-- written: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            log.AppendLine("-- target: " + job.TargetLabel);
            log.AppendLine("-- rollback script: " + path);
            log.AppendLine();
            log.AppendLine("== script");
            log.AppendLine(text);
            log.AppendLine("== result");
            foreach (var o in outs)
                log.AppendLine($"{(o.Skipped ? "skipped" : o.Ok ? "ok" : "failed"),-8} {o.Kind,-9} {o.ObjectName,-40} {o.ElapsedMs} ms" +
                    (o.Error == null ? "" : "  " + o.Error));
            var logPath = Path.Combine(directory, $"sync-{stamp}-log.txt");
            try { await System.IO.File.WriteAllTextAsync(logPath, log.ToString()); }
            catch { logPath = null!; }
            return Json(new
            {
                ok = failAt < 0,
                simulated = true,
                applied = outs.Count(o => o.Ok),
                failed = outs.Count(o => !o.Ok && !o.Skipped),
                skipped = outs.Count(o => o.Skipped),
                rollbackFile = path,
                undoFile = undoPath,
                logFile = logPath,
                elapsedMs = outs.Sum(o => o.ElapsedMs),
                failedIndex = failAt,
                statements = outs,
                error = failAt < 0 ? (string?)null : "Simulated failure for the sample run: the server refused this statement. Nothing was written.",
                lineNumber = (int?)(failAt < 0 ? null : 6),
                serverMessage = (string?)null
            });
        }

        if (request.Target == null)
            return Json(new { ok = false, error = "The target connection is required to execute." });
        var target = Resolve(request.Target);

        IReadOnlyList<PreflightConflict> conflicts;
        try
        {
            conflicts = await SyncRunner.PreflightAsync(target, chosen);
        }
        catch (Exception ex)
        {
            return Json(new
            {
                ok = false,
                refused = true,
                error = "The target could not be checked before running, so nothing was executed: " + ex.Message
            });
        }
        if (conflicts.Count > 0) return Refused(conflicts);

        SyncRunResult result;
        try
        {
            result = await SyncRunner.ExecuteAsync(target, chosen, ordered, directory,
                previousDefinitions: PreviousDefinitions(job));
        }
        catch (Exception ex)
        {
            return Json(new { ok = false, error = ex.Message });
        }

        return Json(new
        {
            ok = result.Ok,
            simulated = false,
            applied = result.Statements.Count(o => o.Ok),
            failed = result.Statements.Count(o => !o.Ok && !o.Skipped),
            skipped = result.Statements.Count(o => o.Skipped),
            rollbackFile = result.RollbackFile,
            undoFile = result.UndoFile,
            logFile = result.LogFile,
            elapsedMs = result.ElapsedMs,
            failedIndex = result.FailedIndex,
            statements = result.Statements,
            error = result.Error,
            lineNumber = result.LineNumber,
            serverMessage = result.ServerMessage,
            cause = result.Cause,
            hint = result.Hint
        });
    }

    /// <summary>
    /// What the + and - columns show: parts (facets) or code lines the source has that the target
    /// does not, and the other way round.
    /// </summary>
    private static (int Plus, int Minus) Counts(ObjectDiff o)
    {
        if (o.Kind is ObjectKind.Procedure or ObjectKind.View or ObjectKind.Function or ObjectKind.Trigger)
        {
            var source = o.Facets.FirstOrDefault(f => f.Name == "definition")?.SourceText;
            var target = o.Facets.FirstOrDefault(f => f.Name == "definition")?.TargetText;
            if (o.Status == DiffStatus.OnlyInSource) return (Lines(source), 0);
            if (o.Status == DiffStatus.OnlyInTarget) return (0, Lines(target));
            return LinesDiff(source, target);
        }
        var plus = o.Facets.Count(f => f.Status == FacetStatus.Added);
        var minus = o.Facets.Count(f => f.Status == FacetStatus.Removed);
        if (o.Status == DiffStatus.OnlyInSource && plus == 0 && minus == 0) plus = 1;
        if (o.Status == DiffStatus.OnlyInTarget && plus == 0 && minus == 0) minus = 1;
        return (plus, minus);
    }

    private static int Lines(string? text)
        => string.IsNullOrWhiteSpace(text) ? 0 : text.Split('\n').Count(l => l.Trim().Length > 0);

    private static (int Plus, int Minus) LinesDiff(string? source, string? target)
    {
        var a = string.IsNullOrWhiteSpace(source) ? Array.Empty<string>() : source.Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0).ToArray();
        var b = string.IsNullOrWhiteSpace(target) ? Array.Empty<string>() : target.Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0).ToArray();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var line in b) counts[line] = counts.GetValueOrDefault(line) + 1;
        var plus = 0;
        foreach (var line in a)
        {
            if (counts.TryGetValue(line, out var n) && n > 0) counts[line] = n - 1;
            else plus++;
        }
        return (plus, counts.Values.Sum());
    }

    private static string StatusWord(DiffStatus s) => s switch
    {
        DiffStatus.Same => "same",
        DiffStatus.Different => "different",
        DiffStatus.FormattingOnly => "formatting",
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

/// <summary>One side of the picker as the page remembers it. No password field exists here.</summary>
public sealed class ProfileRequest
{
    public string Side { get; set; } = "src";
    public string? Server { get; set; }
    public string? Auth { get; set; }
    public string? User { get; set; }
    public string? Database { get; set; }
}

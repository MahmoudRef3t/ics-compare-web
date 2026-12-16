using System.Text.Json;

namespace IcsCompare.Web.Services;

/// <summary>One side of the picker as it was left: which server, which login, which database.</summary>
public sealed record SideProfile(string Server, string Auth, string User, string Database);

/// <summary>Everything the picker remembers, as the page receives it. There is no password here.</summary>
public sealed record ProfilesState(SideProfile? Source, SideProfile? Target, Dictionary<string, string> Compared);

/// <summary>
/// Remembers the connection details of each side, and when each database was last compared, so the
/// picker opens on the server he uses and the databases he works with are at the top of the list.
///
/// What is stored is exactly this: server, login, auth mode, database name, and a timestamp per
/// database. Never a password. The password has its own store (CredentialStore) and stays encrypted
/// there. The file is plain JSON because nothing in it is a secret, and because he may want to look
/// at it.
/// </summary>
public sealed class ConnectionProfiles
{
    private readonly string _dir;
    private readonly ILogger<ConnectionProfiles> _log;
    private readonly object _gate = new();

    /// <summary>How many databases keep a last-compared time. Old entries drop off, newest kept.</summary>
    private const int MaxCompared = 200;

    private sealed class StoredSide
    {
        public string Server { get; set; } = "";
        public string Auth { get; set; } = "sql";
        public string User { get; set; } = "";
        public string Database { get; set; } = "";
    }

    private sealed class Stored
    {
        public StoredSide? Source { get; set; }
        public StoredSide? Target { get; set; }
        public Dictionary<string, string> Compared { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public ConnectionProfiles(IWebHostEnvironment env, ILogger<ConnectionProfiles> log)
    {
        _log = log;
        _dir = Path.Combine(env.ContentRootPath, "App_Data");
        try { Directory.CreateDirectory(_dir); }
        catch (Exception ex) { _log.LogError(ex, "The remembered-connection folder could not be created: {Folder}", _dir); }
    }

    public string Folder => _dir;
    private string PathFor() => Path.Combine(_dir, "profiles.json");

    public bool Writable()
    {
        try
        {
            Directory.CreateDirectory(_dir);
            var probe = Path.Combine(_dir, "profiles-probe.tmp");
            File.WriteAllText(probe, "probe");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex)
        {
            _log.LogWarning("The remembered-connection folder is not writable: {Message}", ex.Message);
            return false;
        }
    }

    public ProfilesState Read()
    {
        lock (_gate)
        {
            var stored = Load();
            return new ProfilesState(
                ToProfile(stored.Source),
                ToProfile(stored.Target),
                new Dictionary<string, string>(stored.Compared, StringComparer.OrdinalIgnoreCase));
        }
    }

    /// <summary>Writes one side. An empty server is ignored rather than wiping what is there.</summary>
    public bool SaveSide(string side, SideProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.Server)) return false;
        lock (_gate)
        {
            var stored = Load();
            var s = new StoredSide
            {
                Server = profile.Server.Trim(),
                Auth = profile.Auth == "windows" ? "windows" : "sql",
                User = (profile.User ?? "").Trim(),
                Database = (profile.Database ?? "").Trim()
            };
            if (side == "tgt") stored.Target = s; else stored.Source = s;
            return Write(stored);
        }
    }

    /// <summary>Records that this database was compared, now. Keyed by server and database name.</summary>
    public bool MarkCompared(string server, string database)
    {
        if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(database)) return false;
        lock (_gate)
        {
            var stored = Load();
            stored.Compared[Key(server, database)] = DateTimeOffset.UtcNow.ToString("o");
            if (stored.Compared.Count > MaxCompared)
            {
                foreach (var old in stored.Compared.OrderByDescending(kv => kv.Value, StringComparer.Ordinal)
                             .Skip(MaxCompared).Select(kv => kv.Key).ToList())
                    stored.Compared.Remove(old);
            }
            return Write(stored);
        }
    }

    public static string Key(string server, string database)
        => server.Trim().ToLowerInvariant() + "|" + database.Trim().ToLowerInvariant();

    private static SideProfile? ToProfile(StoredSide? s)
        => s == null || string.IsNullOrWhiteSpace(s.Server)
            ? null
            : new SideProfile(s.Server, string.IsNullOrEmpty(s.Auth) ? "sql" : s.Auth, s.User ?? "", s.Database ?? "");

    private Stored Load()
    {
        var path = PathFor();
        if (!File.Exists(path)) return new Stored();
        try
        {
            var json = File.ReadAllText(path);
            var stored = JsonSerializer.Deserialize<Stored>(json);
            if (stored == null) return new Stored();
            stored.Compared = new Dictionary<string, string>(
                stored.Compared ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
            return stored;
        }
        catch (Exception ex)
        {
            // a damaged file must not stop the app: it starts from nothing and the next write fixes it
            _log.LogWarning("The remembered connection could not be read from {Path}: {Message}", path, ex.Message);
            return new Stored();
        }
    }

    private bool Write(Stored stored)
    {
        var path = PathFor();
        var tmp = path + ".tmp";
        try
        {
            Directory.CreateDirectory(_dir);
            File.WriteAllText(tmp, JsonSerializer.Serialize(stored, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, path, overwrite: true);
            if (!OperatingSystem.IsWindows())
            {
                try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
            }
            return true;
        }
        catch (Exception ex)
        {
            _log.LogWarning("The remembered connection could not be saved to {Path}: {Message}", path, ex.Message);
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            return false;
        }
    }
}

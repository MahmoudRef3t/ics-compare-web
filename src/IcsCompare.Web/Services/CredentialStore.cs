using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace IcsCompare.Web.Services;

public sealed class StoredConnection
{
    public string Server { get; set; } = "";
    public string Auth { get; set; } = "sql";
    public string UserName { get; set; } = "";
    public string Password { get; set; } = "";
    public string Database { get; set; } = "";
    public DateTime LastUsedUtc { get; set; }
}

/// <summary>One saved connection as the page may see it: everything but the password.</summary>
public sealed record SavedConnectionView(string Id, string Server, string Auth, string UserName, string Database, DateTime LastUsedUtc);

public sealed record CredentialState(string Server, string Auth, string UserName, bool HasPassword, string Protection, string? Warning);

/// <summary>
/// Remembers the connection between visits. The password is encrypted with ASP.NET Core Data Protection
/// before it touches the disk; there is no plaintext path and no fallback that stores it unprotected.
/// </summary>
public sealed class CredentialStore
{
    private const string Purpose = "IcsCompare.Credentials.v1";
    private readonly IDataProtector _protector;
    private readonly string _path;
    private readonly ILogger<CredentialStore> _log;
    private readonly string _protection;

    public CredentialStore(IDataProtectionProvider provider, IWebHostEnvironment env, ILogger<CredentialStore> log)
    {
        _protector = provider.CreateProtector(Purpose);
        _log = log;
        var dir = Path.Combine(env.ContentRootPath, "App_Data");
        Directory.CreateDirectory(dir);
        _path = Path.Combine(dir, "credentials.bin");
        _protection = OperatingSystem.IsWindows() ? "Windows DPAPI" : "Data Protection key ring, file permissions";
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(_path, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { /* file may not exist yet */ }
        }
    }

    public string Protection => _protection;

    public CredentialState Read()
    {
        var stored = Load();
        if (stored == null) return new CredentialState("", "sql", "", false, _protection, null);
        return new CredentialState(stored.Server, stored.Auth, stored.UserName, !string.IsNullOrEmpty(stored.Password), _protection, null);
    }

    public StoredConnection? Load()
        => LoadAll().OrderByDescending(c => c.LastUsedUtc).FirstOrDefault();

    /// <summary>Every saved connection, newest use first. Passwords stay inside this class.</summary>
    public IReadOnlyList<StoredConnection> LoadAll()
    {
        if (!File.Exists(_path)) return Array.Empty<StoredConnection>();
        try
        {
            var bytes = File.ReadAllBytes(_path);
            var json = Encoding.UTF8.GetString(_protector.Unprotect(bytes));
            if (json.TrimStart().StartsWith("[", StringComparison.Ordinal))
                return JsonSerializer.Deserialize<List<StoredConnection>>(json) ?? new List<StoredConnection>();
            var single = JsonSerializer.Deserialize<StoredConnection>(json);
            return single == null ? Array.Empty<StoredConnection>() : new[] { single };
        }
        catch (Exception ex)
        {
            _log.LogWarning("Stored connection could not be read: {Message}", ex.Message);
            return Array.Empty<StoredConnection>();
        }
    }

    public IReadOnlyList<SavedConnectionView> List()
        => LoadAll()
            .OrderByDescending(c => c.LastUsedUtc)
            .Select(c => new SavedConnectionView(Id(c), c.Server, c.Auth, c.UserName, c.Database, c.LastUsedUtc))
            .ToList();

    /// <summary>Same server, auth mode and login replace the earlier entry instead of piling up.</summary>
    public static string Id(StoredConnection c) => (c.Server + "|" + c.Auth + "|" + c.UserName + "|" + c.Database).ToLowerInvariant();

    public void Save(StoredConnection connection)
    {
        var all = LoadAll().ToList();
        connection.LastUsedUtc = DateTime.UtcNow;
        var id = Id(connection);
        var index = all.FindIndex(c => Id(c) == id);
        if (index >= 0) all[index] = connection; else all.Add(connection);
        var json = JsonSerializer.SerializeToUtf8Bytes(all.TakeLast(50).ToList());
        var protectedBytes = _protector.Protect(json);
        File.WriteAllBytes(_path, protectedBytes);
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(_path, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
        }
    }

    public void Clear()
    {
        try { if (File.Exists(_path)) File.Delete(_path); } catch { }
    }

    /// <summary>Forgets one saved connection by the id the page was given.</summary>
    public bool Forget(string id)
    {
        var all = LoadAll().Where(c => Id(c) != id).ToList();
        if (all.Count == 0) { Clear(); return true; }
        var json = JsonSerializer.SerializeToUtf8Bytes(all);
        File.WriteAllBytes(_path, _protector.Protect(json));
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(_path, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
        }
        return true;
    }

    /// <summary>The password for a saved connection, used when the page sends the stored marker.</summary>
    public StoredConnection? Find(string server, string auth, string userName)
        => LoadAll().FirstOrDefault(c =>
            string.Equals(c.Server, server, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.Auth, auth, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.UserName, userName, StringComparison.OrdinalIgnoreCase));
}

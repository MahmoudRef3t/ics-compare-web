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
}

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
    {
        if (!File.Exists(_path)) return null;
        try
        {
            var bytes = File.ReadAllBytes(_path);
            var json = _protector.Unprotect(bytes);
            return JsonSerializer.Deserialize<StoredConnection>(json);
        }
        catch (Exception ex)
        {
            _log.LogWarning("Stored connection could not be read: {Message}", ex.Message);
            return null;
        }
    }

    public void Save(StoredConnection connection)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(connection);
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
}

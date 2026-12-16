using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace IcsCompare.Web.Services;

public sealed record CredentialState(bool HasSource, bool HasTarget, string Protection);

/// <summary>
/// Remembers one thing and one thing only: the password. No server, no login, no database name.
/// The password is encrypted with ASP.NET Core Data Protection before it touches the disk;
/// there is no plaintext path and no fallback that stores it unprotected.
/// </summary>
public sealed class CredentialStore
{
    private const string Purpose = "IcsCompare.Password.v3";
    private readonly IDataProtector _protector;
    private readonly string _dir;
    private readonly ILogger<CredentialStore> _log;
    private readonly string _protection;

    private sealed class Stored
    {
        public string Password { get; set; } = "";
    }

    public CredentialStore(IDataProtectionProvider provider, IWebHostEnvironment env, ILogger<CredentialStore> log)
    {
        _protector = provider.CreateProtector(Purpose);
        _log = log;
        _dir = Path.Combine(env.ContentRootPath, "App_Data");
        Directory.CreateDirectory(_dir);
        _protection = OperatingSystem.IsWindows() ? "Windows DPAPI" : "Data Protection key ring, file permissions";
    }

    public string Protection => _protection;

    /// <summary>Each side keeps its own saved password: the two servers usually have different ones.</summary>
    private string PathFor(string side) => Path.Combine(_dir, side == "tgt" ? "password-tgt.bin" : "password-src.bin");

    public CredentialState Read() => new(Load("src") != null, Load("tgt") != null, _protection);

    /// <summary>The saved password, or null when nothing is saved or the file cannot be read.</summary>
    public string? Load(string side)
    {
        var _path = PathFor(side);
        if (!File.Exists(_path)) return null;
        try
        {
            var json = Encoding.UTF8.GetString(_protector.Unprotect(File.ReadAllBytes(_path)));
            var stored = JsonSerializer.Deserialize<Stored>(json);
            return string.IsNullOrEmpty(stored?.Password) ? null : stored!.Password;
        }
        catch (Exception ex)
        {
            _log.LogWarning("The saved password could not be read: {Message}", ex.Message);
            return null;
        }
    }

    public void Save(string side, string password)
    {
        var _path = PathFor(side);
        var json = JsonSerializer.SerializeToUtf8Bytes(new Stored { Password = password });
        File.WriteAllBytes(_path, _protector.Protect(json));
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(_path, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
        }
    }

    public void Clear()
    {
        foreach (var side in new[] { "src", "tgt" })
        {
            try { var p = PathFor(side); if (File.Exists(p)) File.Delete(p); } catch { }
        }
    }
}

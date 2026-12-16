using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace IcsCompare.Web.Services;

public sealed record CredentialState(bool HasSource, bool HasTarget, string Protection, bool Writable, string Folder);

public sealed record SaveResult(bool Ok, string? Error);

/// <summary>
/// Remembers one thing and one thing only: the password. No server, no login, no database name.
/// The password is encrypted with ASP.NET Core Data Protection before it touches the disk;
/// there is no plaintext path and no fallback that stores it unprotected.
/// A save that cannot happen is reported, never swallowed: the screen says the password was not
/// saved and why, instead of leaving a ticked box that means nothing.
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
        _protection = OperatingSystem.IsWindows() ? "Windows DPAPI" : "Data Protection key ring, file permissions";
        try
        {
            Directory.CreateDirectory(_dir);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "The saved-password folder could not be created: {Folder}", _dir);
        }
    }

    public string Protection => _protection;

    /// <summary>The folder the password file lives in, so a failure can name it.</summary>
    public string Folder => _dir;

    /// <summary>Each side keeps its own saved password: the two servers usually have different ones.</summary>
    private string PathFor(string side) => Path.Combine(_dir, side == "tgt" ? "password-tgt.bin" : "password-src.bin");

    /// <summary>True when the app can actually write in its store folder. A read-only folder is a real
    /// state, not an error: the box is turned off and the reason is shown.</summary>
    public bool Writable()
    {
        try
        {
            Directory.CreateDirectory(_dir);
            var probe = Path.Combine(_dir, "write-probe.tmp");
            File.WriteAllText(probe, "probe");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex)
        {
            _log.LogWarning("The saved-password folder is not writable: {Message}", ex.Message);
            return false;
        }
    }

    public CredentialState Read() => new(Load("src") != null, Load("tgt") != null, _protection, Writable(), _dir);

    /// <summary>The saved password, or null when nothing is saved or the file cannot be read.</summary>
    public string? Load(string side)
    {
        var path = PathFor(side);
        if (!File.Exists(path)) return null;
        try
        {
            var json = Encoding.UTF8.GetString(_protector.Unprotect(File.ReadAllBytes(path)));
            var stored = JsonSerializer.Deserialize<Stored>(json);
            return string.IsNullOrEmpty(stored?.Password) ? null : stored!.Password;
        }
        catch (Exception ex)
        {
            _log.LogWarning("The saved password could not be read: {Message}", ex.Message);
            return null;
        }
    }

    /// <summary>Writes the password for one side. The failure reason is returned, never swallowed.</summary>
    public SaveResult Save(string side, string password)
    {
        var path = PathFor(side);
        try
        {
            Directory.CreateDirectory(_dir);
            var json = JsonSerializer.SerializeToUtf8Bytes(new Stored { Password = password });
            File.WriteAllBytes(path, _protector.Protect(json));
            if (!OperatingSystem.IsWindows())
            {
                try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
            }
            return new SaveResult(true, null);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "The password could not be saved to {Path}", path);
            var reason = ex switch
            {
                UnauthorizedAccessException => "this account is not allowed to write in " + _dir,
                DirectoryNotFoundException => "the folder " + _dir + " does not exist",
                IOException => "the file " + path + " could not be written (" + ex.Message + ")",
                _ => ex.Message
            };
            return new SaveResult(false, reason);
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

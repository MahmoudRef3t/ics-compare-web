using IcsCompare.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// The picker remembers which server, login and database each side was left on, and when each
/// database was last compared. These tests hold that to the one rule that matters: no password is
/// ever in that file, and a damaged file never stops the app.
/// </summary>
public class ProfilesTests : IDisposable
{
    private sealed class Env : IWebHostEnvironment
    {
        public string WebRootPath { get; set; } = "";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ApplicationName { get; set; } = "test";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = "";
        public string EnvironmentName { get; set; } = "Development";
    }

    private readonly string _root = Path.Combine(Path.GetTempPath(), "ics-profiles-" + Guid.NewGuid().ToString("N"));

    private ConnectionProfiles Store()
    {
        Directory.CreateDirectory(_root);
        return new ConnectionProfiles(new Env { ContentRootPath = _root }, NullLogger<ConnectionProfiles>.Instance);
    }

    private string FilePath => Path.Combine(_root, "App_Data", "profiles.json");

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public void EachSideIsRememberedAndComesBack()
    {
        var store = Store();
        Assert.True(store.SaveSide("src", new SideProfile("SRV-SQL01", "sql", "sa", "ICS_ZOOM_PROD")));
        Assert.True(store.SaveSide("tgt", new SideProfile("SRV-SQL02\\ICS", "windows", "", "ICS_ZOOM_TEST")));

        var state = store.Read();
        Assert.NotNull(state.Source);
        Assert.Equal("SRV-SQL01", state.Source!.Server);
        Assert.Equal("sql", state.Source.Auth);
        Assert.Equal("sa", state.Source.User);
        Assert.Equal("ICS_ZOOM_PROD", state.Source.Database);
        Assert.NotNull(state.Target);
        Assert.Equal("SRV-SQL02\\ICS", state.Target!.Server);
        Assert.Equal("windows", state.Target.Auth);
        Assert.Equal("ICS_ZOOM_TEST", state.Target.Database);
    }

    [Fact]
    public void TheRememberedFileHoldsNoPassword()
    {
        var store = Store();
        store.SaveSide("src", new SideProfile("SRV-SQL01", "sql", "sa", "ICS_ZOOM_PROD"));

        var text = File.ReadAllText(FilePath);
        Assert.DoesNotContain("pass", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret", text, StringComparison.OrdinalIgnoreCase);
        // and the only things it does hold are the four facts per side plus the compare times
        Assert.Contains("SRV-SQL01", text);
        Assert.Contains("ICS_ZOOM_PROD", text);
    }

    [Fact]
    public void AComparedDatabaseIsRecordedUnderItsServerAndName()
    {
        var store = Store();
        Assert.True(store.MarkCompared("SRV-SQL01", "ICS_ZOOM_PROD"));
        var state = store.Read();
        var key = ConnectionProfiles.Key("srv-sql01", "ics_zoom_prod");
        Assert.True(state.Compared.ContainsKey(key), "the key is server|database, case-insensitive");
        Assert.True(DateTimeOffset.TryParse(state.Compared[key], out var when));
        Assert.True((DateTimeOffset.UtcNow - when).TotalMinutes < 5);
    }

    [Fact]
    public void ADamagedFileDoesNotStopTheApp()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, "{ this is not json");
        var store = Store();
        var state = store.Read();
        Assert.Null(state.Source);
        Assert.Null(state.Target);
        Assert.Empty(state.Compared);

        // and the next write replaces it with a good file
        Assert.True(store.SaveSide("src", new SideProfile("SRV-SQL01", "sql", "sa", "DB1")));
        Assert.Equal("SRV-SQL01", store.Read().Source!.Server);
    }

    [Fact]
    public void AnEmptyServerIsIgnoredInsteadOfWipingWhatIsRemembered()
    {
        var store = Store();
        store.SaveSide("src", new SideProfile("SRV-SQL01", "sql", "sa", "DB1"));
        Assert.False(store.SaveSide("src", new SideProfile("   ", "sql", "sa", "")));
        Assert.Equal("SRV-SQL01", store.Read().Source!.Server);
    }
}

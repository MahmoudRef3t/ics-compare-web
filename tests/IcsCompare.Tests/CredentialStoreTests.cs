using System.Text;
using IcsCompare.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// The saved password is the one thing that must survive a restart. These tests exercise the real
/// store against a real key ring on disk, including the restart: a second store built from the same
/// key folder has to read what the first one wrote.
/// </summary>
public class CredentialStoreTests
{
    private sealed class Env : IWebHostEnvironment
    {
        public Env(string root) { ContentRootPath = root; ContentRootFileProvider = new NullFileProvider(); WebRootPath = root; WebRootFileProvider = new NullFileProvider(); }
        public string ApplicationName { get; set; } = "IcsCompare";
        public IFileProvider WebRootFileProvider { get; set; }
        public string WebRootPath { get; set; }
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; }
        public IFileProvider ContentRootFileProvider { get; set; }
    }

    private static (string Root, string Keys, string App) NewFolder()
    {
        var root = Path.Combine(Path.GetTempPath(), "ics-cred-" + Guid.NewGuid().ToString("N"));
        var keys = Path.Combine(root, "keys");
        var app = Path.Combine(root, "app");
        Directory.CreateDirectory(keys);
        Directory.CreateDirectory(app);
        return (root, keys, app);
    }

    private static CredentialStore Store(string keys, string app)
        => new(DataProtectionProvider.Create(new DirectoryInfo(keys)), new Env(app), NullLogger<CredentialStore>.Instance);

    [Fact]
    public void TheSavedPasswordComesBackAfterARestart()
    {
        var (root, keys, app) = NewFolder();
        try
        {
            var first = Store(keys, app);
            var saved = first.Save("src", "s3cret-Pass!");
            Assert.True(saved.Ok, "the save reported a failure: " + saved.Error);
            Assert.True(File.Exists(Path.Combine(app, "App_Data", "password-src.bin")),
                "the password file was not written to " + Path.Combine(app, "App_Data"));

            // a new process: new store, new key ring read from the same folder
            var afterRestart = Store(keys, app);
            Assert.Equal("s3cret-Pass!", afterRestart.Load("src"));
            var state = afterRestart.Read();
            Assert.True(state.HasSource, "the restarted app does not report a saved source password");
            Assert.False(state.HasTarget, "the target side must stay empty");
            Assert.True(state.Writable, "the store folder reports itself as not writable");
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void TheFileOnDiskNeverContainsThePlaintext()
    {
        var (root, keys, app) = NewFolder();
        try
        {
            var store = Store(keys, app);
            Assert.True(store.Save("tgt", "Plain-Text-Should-Not-Appear").Ok);
            var bytes = File.ReadAllBytes(Path.Combine(app, "App_Data", "password-tgt.bin"));
            var text = Encoding.UTF8.GetString(bytes);
            Assert.DoesNotContain("Plain-Text-Should-Not-Appear", text);
            Assert.Contains("Plain-Text-Should-Not-Appear", store.Load("tgt"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void AStoreThatCannotWriteSaysSoInsteadOfPretending()
    {
        var (root, keys, app) = NewFolder();
        try
        {
            // a file where the App_Data folder should be: the write cannot succeed
            var blocked = Path.Combine(app, "App_Data");
            File.WriteAllText(blocked, "not a folder");
            var store = Store(keys, app);
            var result = store.Save("src", "whatever");
            Assert.False(result.Ok, "a save that cannot write must report failure");
            Assert.False(string.IsNullOrWhiteSpace(result.Error), "the failure carries no reason");
            Assert.Contains("App_Data", result.Error!, StringComparison.OrdinalIgnoreCase);
            Assert.False(store.Read().Writable, "the store should report itself as not writable");
        }
        finally { Directory.Delete(root, true); }
    }
}

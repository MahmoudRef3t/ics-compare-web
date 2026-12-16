using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using IcsCompare.Web.Core;
using IcsCompare.Web.Data;
using Xunit;

namespace IcsCompare.Tests;

/// <summary>
/// The row question the manual-step check asks is answered from the catalog, and it can never throw.
/// A probe that fails used to take the whole compare with it; now it degrades to "unknown" for that
/// one table, and unknown holds the statement back instead of letting it run blind.
/// </summary>
public class ManualStepProbeTests
{
    [Fact]
    public async Task AnUnreachableTargetIsUnknownAndNeverThrows()
    {
        // nothing listens on port 1, so the connection attempt fails at once
        var target = new ConnectionRequest
        {
            Server = "no-such-host.invalid",
            Database = "master",
            UseWindowsAuth = false,
            UserName = "sa",
            Password = "not-a-real-password",
            TrustServerCertificate = true
        };

        var states = await ManualSteps.TableRowStatesAsync(target, new[] { "dbo.SOME_TABLE" });

        Assert.True(states.ContainsKey("dbo.some_table"));
        Assert.Null(states["dbo.some_table"].HasRows);
        Assert.False(string.IsNullOrWhiteSpace(states["dbo.some_table"].Why));

        // and the set the plan uses holds the statement back, because it is not known to be empty
        var nonEmpty = await ManualSteps.NonEmptyTablesAsync(target, new[] { "dbo.SOME_TABLE" });
        Assert.Contains("dbo.some_table", nonEmpty);
    }

    [Fact]
    public void AnUnknownTableIsHeldBackWithItsOwnReason()
    {
        var chosen = new List<(int, ScriptStatement)>
        {
            (0, new ScriptStatement
            {
                Group = "Alter", ObjectName = "dbo.T", Kind = "COLUMN",
                Text = "ALTER TABLE [dbo].[T] ADD [X] INT NOT NULL;\nGO"
            })
        };
        var unknown = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["dbo.t"] = "the catalog could not answer: timeout" };

        var findings = ManualSteps.Find(chosen, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "dbo.t" }, unknown);

        var f = Assert.Single(findings);
        Assert.Equal(0, f.Index);
        Assert.Contains("could not be checked", f.Why, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("timeout", f.Why, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AKnownNonEmptyTableKeepsThePlainReason()
    {
        var chosen = new List<(int, ScriptStatement)>
        {
            (0, new ScriptStatement
            {
                Group = "Alter", ObjectName = "dbo.T", Kind = "COLUMN",
                Text = "ALTER TABLE [dbo].[T] ADD [X] INT NOT NULL;\nGO"
            })
        };

        var findings = ManualSteps.Find(chosen, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "dbo.t" });

        var f = Assert.Single(findings);
        Assert.Contains("already holds rows", f.Why, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("could not be checked", f.Why, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task NoTablesAsksNothingAndReturnsNothing()
    {
        var target = new ConnectionRequest { Server = "no-such-host.invalid", Database = "master", UserName = "sa", Password = "x" };
        var states = await ManualSteps.TableRowStatesAsync(target, Array.Empty<string>());
        Assert.Empty(states);
    }
}

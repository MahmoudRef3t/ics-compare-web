using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace IcsCompare.Tests;

/// <summary>
/// The page and its script have to agree on which elements exist. A script line that sets a property
/// on an element the view no longer renders throws inside a click handler, and the page looks like it
/// crashed: that is exactly how changing a database broke the compare screen. Every element the script
/// touches directly must therefore exist, either in the view or created by the script itself.
/// </summary>
public class UiElementTests
{
    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "src", "IcsCompare.Web")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    [Fact]
    public void EveryElementTheScriptWritesToExists()
    {
        var root = Root();
        var js = File.ReadAllText(Path.Combine(root, "src", "IcsCompare.Web", "wwwroot", "js", "app.js"));
        var view = File.ReadAllText(Path.Combine(root, "src", "IcsCompare.Web", "Views", "Compare", "Index.cshtml"));

        var ids = new HashSet<string>(Regex.Matches(view, "id=\"([A-Za-z0-9_-]+)\"").Select(m => m.Groups[1].Value));
        foreach (Match m in Regex.Matches(js, "id=\"([A-Za-z0-9_-]+)\"")) ids.Add(m.Groups[1].Value);
        foreach (Match m in Regex.Matches(js, "id=\\\\'([A-Za-z0-9_-]+)\\\\'")) ids.Add(m.Groups[1].Value);

        var broken = new List<string>();
        var lines = js.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            foreach (Match m in Regex.Matches(lines[i], @"\$\('([A-Za-z0-9_-]+)'\)\.([A-Za-z]+)"))
            {
                var id = m.Groups[1].Value;
                if (!ids.Contains(id)) broken.Add($"line {i + 1}: $('#{id}').{m.Groups[2].Value}");
            }
        }

        Assert.True(broken.Count == 0,
            "the script writes to elements the page does not have:" + Environment.NewLine + string.Join(Environment.NewLine, broken));
    }
}

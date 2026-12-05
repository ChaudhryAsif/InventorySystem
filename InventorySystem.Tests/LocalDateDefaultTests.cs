namespace InventorySystem.Tests;

// Date boxes must use the user's own day. toISOString() is UTC: yesterday after midnight, and the 1st of a month becomes the day before.
public class LocalDateDefaultTests
{
    [Fact] public void NoScreenTakesADateFromToIsoString()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder != null && !File.Exists(Path.Combine(folder.FullName, "InventorySystem", "wwwroot", "js", "local-date.js"))) folder = folder.Parent;
        Assert.NotNull(folder);
        var web = Path.Combine(folder.FullName, "InventorySystem");
        var offenders = new[] { Path.Combine(web, "Views"), Path.Combine(web, "wwwroot", "js") }
            .SelectMany(d => Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories))
            .Where(f => (f.EndsWith(".cshtml") || f.EndsWith(".js")) && !f.EndsWith(".min.js")
                // These two build the local day themselves.
                && Path.GetFileName(f) is not ("report-filters.js" or "local-date.js"))
            .Where(f => File.ReadAllText(f).Contains("toISOString().split"))
            .Select(f => Path.GetRelativePath(web, f));
        Assert.Empty(offenders);
    }
}

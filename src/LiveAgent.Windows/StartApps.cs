namespace LiveAgent.Windows;

public sealed record StartApp(string Name, string ParsingName);

/// <summary>
/// The apps listed in the Start menu ("shell:AppsFolder"), with their localized names — the same list
/// Get-StartApps shows. Covers both desktop programs and Store apps such as Calculator and Settings.
/// </summary>
public static class StartApps
{
    private const string AppsFolder = "shell:::{4234d49b-0245-4df3-b780-3893943456e1}";

    public static IReadOnlyList<StartApp> List()
    {
        var shellType = Type.GetTypeFromProgID("Shell.Application");
        if (shellType is null) return [];
        dynamic? shell = null;
        try
        {
            shell = Activator.CreateInstance(shellType);
            var folder = shell!.NameSpace(AppsFolder);
            if (folder is null) return [];
            var apps = new List<StartApp>();
            foreach (var item in folder.Items())
            {
                string name = item.Name;
                string path = item.Path;
                if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(path)) apps.Add(new StartApp(name, path));
            }
            return apps;
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            return [];
        }
        finally
        {
            if (shell is not null) System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell);
        }
    }

    /// <summary>Exact name, then prefix, then contains (all case-insensitive).</summary>
    public static StartApp? Find(IReadOnlyList<StartApp> apps, string name)
    {
        name = name.Trim();
        return apps.FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? apps.Where(a => a.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase)).OrderBy(a => a.Name.Length).FirstOrDefault()
            ?? apps.Where(a => a.Name.Contains(name, StringComparison.OrdinalIgnoreCase)).OrderBy(a => a.Name.Length).FirstOrDefault();
    }

    /// <summary>Names sharing the most characters with the request, to help the planner retry.</summary>
    public static IReadOnlyList<string> Suggest(IReadOnlyList<StartApp> apps, string name, int count = 6) =>
        apps.Select(a => (a.Name, Score: a.Name.ToLowerInvariant().Intersect(name.ToLowerInvariant()).Count()))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score).ThenBy(x => x.Name.Length)
            .Take(count).Select(x => x.Name).ToList();
}

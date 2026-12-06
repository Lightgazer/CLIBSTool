namespace CLIBSTool;

internal static class ArchiveCopies
{
    private static readonly Dictionary<string, string> Copies = new(StringComparer.OrdinalIgnoreCase)
    {
        [Path.Combine("cDATA3", "0", "athmap05.ar")] = "2456",
        [Path.Combine("cDATA3", "1", "athmap04.ar")] = "2457",
        [Path.Combine("cDATA3", "2", "athmap01.ar")] = "2460",
        [Path.Combine("cDATA3", "4", "athmap06.ar")] = "2455",
        [Path.Combine("cDATA3", "6", "athmap03.ar")] = "2458",
        [Path.Combine("cDATA3", "8", "evm0320.ar")] = "2412",
        [Path.Combine("cDATA3", "11", "athmap02.ar")] = "2459",
        [Path.Combine("cDATA3", "13", "mission.ar")] = "2261",
        [Path.Combine("cDATA3", "13", "evitem.ar")] = "2449",
        [Path.Combine("cDATA3", "13", "qlistwp.ar")] = "2931",
        [Path.Combine("cDATA3", "13", "qitemwp.ar")] = "2932",
        [Path.Combine("cDATA3", "13", "misswp2.ar")] = "2939",
        [Path.Combine("cDATA3", "13", "misswp.ar")] = "2940",
        [Path.Combine("cDATA3", "14", "evm0050.ar")] = "2435",
        [Path.Combine("cDATA3", "14", "guidemsg.ar")] = "2283",
        [Path.Combine("cDATA3", "14", "namene.ar")] = "552",
        // Keep the migration marker last so an interrupted cleanup can be retried.
        [Path.Combine("cDATA3", "14", "sysfont.ar")] = "549"
    };

    public static void ApplyMigration(TrackedFiles tracked)
    {
        const string LegacyCopy = "549";
        if (!Directory.Exists(Path.Combine("DATA3", LegacyCopy))) return;

        foreach (string id in Copies.Values)
            tracked.ForgetFile(Path.Combine("pDATA3", id));

        foreach (string id in Copies.Values)
        {
            DeleteDirectory(Path.Combine("Pictures", id));
            DeleteDirectory(Path.Combine("Script", id));
            DeleteFile(Path.Combine("Script", id + ".msg.txt"));
            DeleteDirectory(Path.Combine("DATA3", id));
        }
    }

    private static void DeleteDirectory(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }

    private static void DeleteFile(string path)
    {
        if (File.Exists(path)) File.Delete(path);
    }

    public static string GetOriginalPath(string id) =>
        Copies.FirstOrDefault(copy => copy.Value == id).Key;

    public static IEnumerable<string> GetChangedCopyIds(TrackedFiles tracked) =>
        Copies.Where(copy => tracked.IsChanged(copy.Key) && File.Exists(copy.Key))
            .Select(copy => copy.Value);
}

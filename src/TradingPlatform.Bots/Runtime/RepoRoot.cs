namespace TradingPlatform.Bots;

/// <summary>Walks up from a host content root to the folder that holds the USD-M universe file.</summary>
public static class RepoRoot
{
    public const string UniverseMarker = "src/TradingPlatform.Api/data/futures-universe.json";

    public static string Find(string start)
    {
        var dir = new DirectoryInfo(start);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "TradingPlatform.Api", "data", "futures-universe.json")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        return start;
    }
}

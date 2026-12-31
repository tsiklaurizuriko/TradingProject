using System.Text.Json;

namespace TradingPlatform.Bots;

/// <summary>Atomic JSON book read/write used by the desk workers. Damaged files fall back to the previous .bak save.</summary>
public static class JsonBookStore
{
    public static async Task<T> LoadAsync<T>(
        string path,
        Func<T> create,
        Action<T>? normalize,
        CancellationToken cancellationToken)
        where T : class
    {
        if (!File.Exists(path))
        {
            return File.Exists(path + ".bak")
                ? await ReadAsync(path + ".bak", create, normalize, cancellationToken)
                : create();
        }

        try
        {
            return await ReadAsync(path, create, normalize, cancellationToken);
        }
        catch (JsonException) when (File.Exists(path + ".bak"))
        {
            return await ReadAsync(path + ".bak", create, normalize, cancellationToken);
        }
    }

    public static async Task<T> ReadAsync<T>(
        string path,
        Func<T> create,
        Action<T>? normalize,
        CancellationToken cancellationToken)
        where T : class
    {
        var book = JsonSerializer.Deserialize<T>(await File.ReadAllTextAsync(path, cancellationToken)) ?? create();
        normalize?.Invoke(book);
        return book;
    }

    /// <summary>Written to a temp file and swapped in, so a crash mid-write leaves the last good state and a .bak copy.</summary>
    public static async Task SaveAsync<T>(string path, T book, JsonSerializerOptions json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(book, json), CancellationToken.None);
        if (File.Exists(path))
        {
            File.Replace(temp, path, path + ".bak", ignoreMetadataErrors: true);
        }
        else
        {
            File.Move(temp, path);
        }
    }
}

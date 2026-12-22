using Angel9.Core.IO;

namespace Angel9.App.ViewModels;

/// <summary>The files and folders opened last, newest first, kept in a text file between runs.</summary>
public sealed class RecentFiles(string path)
{
    public const int MaxCount = 12;

    public static string DefaultPath => Path.Combine(AppDataFolder.Root, "recent.txt");

    public IReadOnlyList<string> Load()
    {
        try
        {
            return File.Exists(path)
                ? [.. File.ReadAllLines(path).Where(line => line.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxCount)]
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Puts <paramref name="opened"/> first and returns the new list. Failing to save only loses the history.</summary>
    public IReadOnlyList<string> Add(IEnumerable<string> opened)
    {
        List<string> list = [.. opened.Reverse(), .. Load()];
        list = [.. list.Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxCount)];
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllLines(path, list);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not worth bothering the user about.
        }

        return list;
    }
}

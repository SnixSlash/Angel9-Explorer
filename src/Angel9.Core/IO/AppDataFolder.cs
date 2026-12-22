namespace Angel9.Core.IO;

/// <summary>
/// The folder where the app and the command line keep their own data: the caches, name lists,
/// settings and recently opened files. It sits under local application data, outside the
/// repository. The tool was called Edge9 before Angel9, and Rpf9 before that, and its folder
/// with it; <see cref="Prepare"/> carries an old folder over so a full game does not have to be
/// scanned again.
/// </summary>
public static class AppDataFolder
{
    public const string Name = "Angel9";

    /// <summary>The folder's earlier names, newest first: Edge9 (until 2026-11-30), then Rpf9 (until 2026-11-27).</summary>
    public static IReadOnlyList<string> LegacyNames { get; } = ["Edge9", "Rpf9"];

    private static readonly string LocalAppData = Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);

    /// <summary>
    /// Names another folder to keep the data in (a portable install, a test against a copy of
    /// the caches). When it is set, nothing is moved or renamed.
    /// </summary>
    public const string OverrideVariable = "ANGEL9_DATA";

    /// <summary>
    /// The folder in use. It is the Angel9 folder unless <see cref="OverrideVariable"/> names
    /// another, or <see cref="Prepare"/> found an old folder it could not move, in which case it
    /// is that old folder.
    /// </summary>
    public static string Root { get; private set; } = Override() ?? Path.Combine(LocalAppData, Name);

    /// <summary>Call once at start, before anything reads or writes app data.</summary>
    public static void Prepare() => Root = Override() ?? Migrate(LocalAppData);

    /// <summary>The folder <see cref="OverrideVariable"/> names, if it is set.</summary>
    private static string? Override() =>
        Environment.GetEnvironmentVariable(OverrideVariable) is { Length: > 0 } folder ? Path.GetFullPath(folder) : null;

    /// <summary>
    /// Returns the folder to use under <paramref name="parent"/>. If the Angel9 folder is missing
    /// (or empty) and an old one exists, the newest old one is renamed to it, which on one drive is
    /// instant whatever it holds; any older one is left alone. If the rename fails, for example
    /// because another program has a file open in it, the old folder is used as it is and the
    /// move is tried again next time. Nothing is created when no folder exists.
    /// </summary>
    public static string Migrate(string parent)
    {
        string current = Path.Combine(parent, Name);
        string? legacy = null;
        try
        {
            legacy = LegacyNames.Select(name => Path.Combine(parent, name)).FirstOrDefault(Directory.Exists);
            if (legacy is null)
            {
                return current;
            }

            if (Directory.Exists(current))
            {
                if (Directory.EnumerateFileSystemEntries(current).Any())
                {
                    return current;
                }

                Directory.Delete(current);
            }

            Directory.Move(legacy, current);
            return current;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another instance may have moved it a moment ago.
            return Directory.Exists(current) ? current : legacy is not null && Directory.Exists(legacy) ? legacy : current;
        }
    }
}

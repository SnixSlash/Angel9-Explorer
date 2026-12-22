namespace Angel9.Core;

/// <summary>What a piece of data is, as far as its leading bytes can tell.</summary>
public enum FileKind
{
    Unknown,
    Archive,
    Resource,
    Audio,
    Video,
    TexturePool,
    Psin,
    Rbf,
    Xml,
    ZlibStream,
}

public static class FileKindExtensions
{
    public static string DisplayName(this FileKind kind) => kind switch
    {
        FileKind.Archive => "RPF9 archive",
        FileKind.Resource => "Resource",
        FileKind.Audio => "Audio (AWC)",
        FileKind.Video => "Video (Bink 2)",
        FileKind.TexturePool => "Texture pool (TTPF)",
        FileKind.Psin => "Metadata (PSIN)",
        FileKind.Rbf => "Metadata (RBF)",
        FileKind.Xml => "XML",
        FileKind.ZlibStream => "zlib stream",
        _ => "Unknown",
    };

    /// <summary>File extension, with the dot, to use when the real name is not known.</summary>
    public static string Extension(this FileKind kind) => kind switch
    {
        FileKind.Archive => ".rpf",
        FileKind.Resource => ".rsc",
        FileKind.Audio => ".awc",
        FileKind.Video => ".bk2",
        FileKind.TexturePool => ".ttpf",
        FileKind.Psin => ".psin",
        FileKind.Rbf => ".rbf",
        FileKind.Xml => ".xml",
        FileKind.ZlibStream => ".zlib",
        _ => ".bin",
    };
}

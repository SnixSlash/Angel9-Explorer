using Angel9.Core.Archives;
using Angel9.Core.IO;

namespace Angel9.Core;

/// <summary>The result of looking at the first bytes of a file.</summary>
/// <param name="Header">Set when the file is an RPF9 archive with a readable header.</param>
/// <param name="HeaderMissing">
/// The file starts with zeros where its header should be, as an unfinished download does; its
/// kind then comes from the file name.
/// </param>
public sealed record ProbeResult(string Path, long Length, FileKind Kind, Rpf9Header? Header, bool HeaderMissing = false);

public static class FileProbe
{
    /// <summary>Reads only the first few bytes, whatever the file size.</summary>
    public static ProbeResult Probe(string path)
    {
        using var source = new FileByteSource(path);
        return Probe(source.Path, source);
    }

    public static ProbeResult Probe(string path, IByteSource source)
    {
        Span<byte> head = stackalloc byte[FileSignature.HeadLength];
        head = head[..source.Read(0, head)];
        return Probe(path, source.Length, head);
    }

    public static ProbeResult Probe(string path, long length, ReadOnlySpan<byte> head)
    {
        FileKind kind = FileSignature.Detect(head);
        Rpf9Header? header = Rpf9Header.TryRead(head, out Rpf9Header parsed) ? parsed : null;

        // Downloads can fill a file in any order, so the header may not have arrived yet. An
        // archive can still be scanned for its contents; a pool needs its header.
        if (kind == FileKind.Unknown && head.Length > 0 && head.IndexOfAnyExcept((byte)0) < 0)
        {
            FileKind named = System.IO.Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".rpf" => FileKind.Archive,
                ".ttpf" => FileKind.TexturePool,
                _ => FileKind.Unknown,
            };
            if (named != FileKind.Unknown)
            {
                return new ProbeResult(path, length, named, null, HeaderMissing: true);
            }
        }

        return new ProbeResult(path, length, kind, header);
    }
}

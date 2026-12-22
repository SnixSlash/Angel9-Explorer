using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Core.Naming;
using Angel9.Formats.Metadata;
using Angel9.Formats.Models;
using Angel9.Formats.Resources;
using Angel9.Formats.Textures;

namespace Angel9.Formats.Export;

public enum ModelFileFormat
{
    Glb,
    Obj,
    Fbx,
}

public enum TextureFileFormat
{
    Png,
    Dds,
}

/// <summary>How entries are written out.</summary>
public sealed record ExportOptions
{
    public ModelFileFormat Models { get; init; } = ModelFileFormat.Glb;

    public TextureFileFormat Textures { get; init; } = TextureFileFormat.Png;

    /// <summary>Replace files that are already there; otherwise they are skipped.</summary>
    public bool Overwrite { get; init; }

    public TilingRules Tiling { get; init; } = TilingRules.Default;

    public NameDictionary Names { get; init; } = NameDictionary.Empty;

    /// <summary>Where models find textures they do not embed; null for their own only.</summary>
    public ITextureLookup? TextureLookup { get; init; }

    /// <summary>Model textures larger than this are written at a smaller level.</summary>
    public long MaxModelTexturePixels { get; init; } = 2048 * 2048;

    /// <summary>
    /// A folder that models' textures are written to once and referred to from there, for batch
    /// exports of many models; null to put each model's textures inside it (GLB, FBX) or beside it (OBJ).
    /// </summary>
    public SharedTextures? SharedTextures { get; init; }

    /// <summary>Models decode their textures now, or (with shared textures) only find them.</summary>
    internal long TexturePixelsToDecode => SharedTextures is null ? MaxModelTexturePixels : ModelResource.TexturesUndecoded;
}

/// <param name="Files">Files written; one entry can give several (a dictionary's textures).</param>
public sealed record ExportResult(int Entries, int Files, int Skipped, int Failed, bool Cancelled, IReadOnlyList<string> Errors);

/// <summary>What writing one entry, or one part of it, gave.</summary>
/// <param name="Skipped">Files already there, kept.</param>
/// <param name="Bytes">Bytes of the files written.</param>
public readonly record struct EntryOutput(int Files, int Skipped, long Bytes);

/// <summary>
/// Writes entries out in the most useful form: models as GLB or OBJ, texture dictionaries as
/// one image per texture, metadata as XML (text tables as text), anything else as its decoded
/// bytes. One entry that fails does not stop the rest.
/// </summary>
public static class EntryExporter
{
    private const int MaxReportedErrors = 5;
    private const int ReportIntervalMilliseconds = 50;

    /// <summary>What <paramref name="entry"/> is written as: "GLB", "PNG images", "XML", "raw data".</summary>
    public static string Describe(ArchiveEntry entry, ExportOptions options) => Plan(entry) switch
    {
        Output.Model => options.Models switch { ModelFileFormat.Glb => "GLB", ModelFileFormat.Fbx => "FBX", _ => "OBJ" },
        Output.Textures => options.Textures == TextureFileFormat.Png ? "PNG images" : "DDS textures",
        Output.Metadata => entry.Content == ContentKind.TextTable ? "text" : "XML",
        Output.Audio => "Ogg Opus, one file per stream",
        _ when entry.Kind == FileKind.Video => "Bink 2 video",
        _ => "raw data",
    };

    public static ExportResult Export(
        IByteSource archive,
        ArchiveIndex index,
        IReadOnlyList<ArchiveEntry> entries,
        string directory,
        ExportOptions options,
        IProgress<ExtractProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var decoder = new EntryDecoder(archive);
        var errors = new List<string>();
        int done = 0, files = 0, skipped = 0, failed = 0;
        bool cancelled = false;
        long lastReport = Environment.TickCount64;
        Directory.CreateDirectory(directory);

        for (int i = 0; i < entries.Count; i++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }

            ArchiveEntry entry = entries[i];
            var writer = new Writer(directory, options.Overwrite);
            try
            {
                Write(archive, index, entry, decoder, options, writer, Stem(entry), cancellationToken);
                done++;
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
                break;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException)
            {
                failed++;
                if (errors.Count < MaxReportedErrors)
                {
                    errors.Add($"{entry.DisplayName}: {ex.Message}");
                }
            }

            files += writer.Files;
            skipped += writer.Skipped;
            long now = Environment.TickCount64;
            if (now - lastReport >= ReportIntervalMilliseconds)
            {
                progress?.Report(new ExtractProgress(i + 1, entries.Count));
                lastReport = now;
            }
        }

        if (!cancelled)
        {
            progress?.Report(new ExtractProgress(entries.Count, entries.Count));
        }

        return new ExportResult(done, files, skipped, failed, cancelled, errors);
    }

    /// <summary>
    /// Writes one entry as <see cref="Export"/> does, its files named from <paramref name="stem"/>
    /// (a path under <paramref name="directory"/> without extension; the entry's file name by default).
    /// </summary>
    /// <exception cref="IOException">Reading or writing failed; also <see cref="InvalidDataException"/> and <see cref="NotSupportedException"/>.</exception>
    public static EntryOutput ExportEntry(IByteSource archive, ArchiveIndex index, ArchiveEntry entry, string directory, ExportOptions options, EntryDecoder decoder, string? stem = null, CancellationToken cancellationToken = default)
    {
        var writer = new Writer(directory, options.Overwrite);
        Write(archive, index, entry, decoder, options, writer, stem ?? Stem(entry), cancellationToken);
        return new EntryOutput(writer.Files, writer.Skipped, writer.Bytes);
    }

    /// <summary>
    /// Writes one part of an entry: drawable <paramref name="part"/> of a model resource (its most
    /// detailed level) as a model, or texture <paramref name="part"/> of a texture dictionary as an
    /// image, to <paramref name="stem"/> under <paramref name="directory"/> plus the format's extension.
    /// </summary>
    /// <returns>Nothing written when the entry has no such part.</returns>
    public static EntryOutput ExportPart(IByteSource archive, ArchiveIndex index, ArchiveEntry entry, int part, string directory, string stem, ExportOptions options, CancellationToken cancellationToken = default)
    {
        var writer = new Writer(directory, options.Overwrite);
        ResourceData data = ResourceAssembler.Assemble(archive, index, entry, cancellationToken);
        if (Plan(entry) == Output.Textures)
        {
            if (ResourceTextures.Find(data).Textures is { } textures && part >= 0 && part < textures.Textures.Count)
            {
                WriteTexture(textures, textures.Textures[part], stem, options, writer);
            }
        }
        else if (ModelResource.TryRead(data, options.Names) is { } models && part >= 0 && part < models.Drawables.Count && models.Drawables[part].Lods.Count > 0)
        {
            DrawableInfo drawable = models.Drawables[part];
            Model model = models.Decode(drawable, drawable.Lods.Min(), options.Names, options.Tiling, options.TexturePixelsToDecode, options.TextureLookup);
            WriteModelFile(model, stem, options, writer);
        }

        return new EntryOutput(writer.Files, writer.Skipped, writer.Bytes);
    }

    /// <summary>
    /// The names of an entry's parts, for <see cref="ExportPart"/>: its drawables' short names, or its
    /// textures' names; empty when it is neither a model resource nor a texture dictionary.
    /// </summary>
    public static IReadOnlyList<string> PartNames(IByteSource archive, ArchiveIndex index, ArchiveEntry entry, NameDictionary names, CancellationToken cancellationToken = default)
    {
        Output plan = Plan(entry);
        if (plan is not (Output.Model or Output.Textures))
        {
            return [];
        }

        ResourceData data = ResourceAssembler.Assemble(archive, index, entry, cancellationToken);
        if (plan == Output.Textures)
        {
            return ResourceTextures.Find(data).Textures is { } textures ? [.. textures.Textures.Select(t => t.Name)] : [];
        }

        return ModelResource.TryRead(data, names) is { } models ? [.. models.Drawables.Select(d => d.ShortName)] : [];
    }

    /// <summary>Writes one texture of a pool or dictionary to <paramref name="stem"/> plus ".png" or ".dds".</summary>
    public static EntryOutput ExportTexture(ITextureSource source, TextureInfo texture, string directory, string stem, ExportOptions options)
    {
        var writer = new Writer(directory, options.Overwrite);
        WriteTexture(source, texture, stem, options, writer);
        return new EntryOutput(writer.Files, writer.Skipped, writer.Bytes);
    }

    /// <summary>The extension a model is written with.</summary>
    public static string ModelExtension(ModelFileFormat format) => format switch { ModelFileFormat.Obj => ".obj", ModelFileFormat.Fbx => ".fbx", _ => ".glb" };

    /// <summary>A folder name for an entry's kind of content: "models", "textures", "metadata", "audio", "video", "other".</summary>
    public static string CategoryFolder(ArchiveEntry entry) => Plan(entry) switch
    {
        Output.Model => "models",
        Output.Textures => "textures",
        Output.Metadata => "metadata",
        Output.Audio => "audio",
        _ when entry.Kind == FileKind.Video => "video",
        _ => "other",
    };

    private static void Write(IByteSource archive, ArchiveIndex index, ArchiveEntry entry, EntryDecoder decoder, ExportOptions options, Writer writer, string stem, CancellationToken cancellationToken)
    {
        bool written = Plan(entry) switch
        {
            Output.Model => WriteModel(archive, index, entry, options, writer, stem, cancellationToken),
            Output.Textures => WriteTextures(archive, index, entry, options, writer, stem, cancellationToken),
            Output.Metadata => WriteMetadata(archive, index, entry, decoder, options, writer, stem, cancellationToken),
            Output.Audio => WriteAudio(archive, entry, writer, stem, cancellationToken),
            _ => false,
        };

        if (!written)
        {
            // Not what its type said, or nothing in it to convert: keep the bytes.
            string directory = Path.GetDirectoryName(stem) is { Length: > 0 } folder ? folder + "/" : string.Empty;
            writer.Write(directory + entry.FileName, stream => decoder.CopyTo(entry, stream, cancellationToken));
        }
    }

    /// <summary>
    /// Writes each texture as an image (or DDS) named after it, into <paramref name="directory"/>.
    /// For a pool or a dictionary already open. One texture that fails does not stop the rest.
    /// </summary>
    /// <param name="nameOf">The file name for a texture, without extension; its own name by default.</param>
    public static ExportResult ExportTextures(
        ITextureSource source,
        IReadOnlyList<TextureInfo> textures,
        string directory,
        ExportOptions options,
        Func<TextureInfo, string>? nameOf = null,
        IProgress<ExtractProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var writer = new Writer(directory, options.Overwrite);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var errors = new List<string>();
        int done = 0, failed = 0;
        bool cancelled = false;
        long lastReport = Environment.TickCount64;
        bool png = options.Textures == TextureFileFormat.Png;
        for (int i = 0; i < textures.Count; i++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }

            TextureInfo texture = textures[i];
            string stem = SafePath.SanitizeSegment(nameOf?.Invoke(texture) ?? texture.Name);
            string name = stem;
            for (int n = 2; !used.Add(name); n++)
            {
                name = $"{stem}_{n}";
            }

            try
            {
                if (png)
                {
                    writer.Write(name + ".png", stream => TextureExport.WritePng(stream, source, texture, 0, options.Tiling));
                }
                else
                {
                    writer.Write(name + ".dds", stream => TextureExport.WriteDds(stream, source, texture, options.Tiling));
                }

                done++;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException)
            {
                failed++;
                if (errors.Count < MaxReportedErrors)
                {
                    errors.Add($"{name}: {ex.Message}");
                }
            }

            long now = Environment.TickCount64;
            if (now - lastReport >= ReportIntervalMilliseconds)
            {
                progress?.Report(new ExtractProgress(i + 1, textures.Count));
                lastReport = now;
            }
        }

        return new ExportResult(done, writer.Files, writer.Skipped, failed, cancelled, errors);
    }

    private enum Output
    {
        Raw,
        Model,
        Textures,
        Metadata,
        Audio,
    }

    private static Output Plan(ArchiveEntry entry) => entry.Category switch
    {
        EntryCategory.AudioVideo when entry.Kind == FileKind.Audio => Output.Audio,
        EntryCategory.Models => Output.Model,
        EntryCategory.Textures when entry.Kind == FileKind.Resource => Output.Textures,
        EntryCategory.Metadata => Output.Metadata,
        EntryCategory.Text when entry.Content == ContentKind.TextTable => Output.Metadata,
        _ => Output.Raw,
    };

    /// <summary>"prop_bin_0000001010": the entry's file name without its extension.</summary>
    private static string Stem(ArchiveEntry entry) => Path.GetFileNameWithoutExtension(entry.FileName);

    /// <summary>
    /// Each stream of an AWC container in a folder named after the entry, named by its id: Opus
    /// as Ogg Opus, XMA2 as XMA, PCM as WAV. Only the header and each stream's data are read.
    /// </summary>
    private static bool WriteAudio(IByteSource archive, ArchiveEntry entry, Writer writer, string stem, CancellationToken cancellationToken)
    {
        IByteSource bytes = StoredMedia.Bytes(archive, entry);
        if (Media.AwcContainer.TryRead(bytes) is not { } awc)
        {
            return false;
        }

        bool any = false;
        foreach (Media.AwcStream stream in awc.Streams)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Media.AudioExport.Effective(awc, stream, Media.AudioFileFormat.Ogg) is not { } format)
            {
                continue;
            }

            writer.Write($"{stem}/{stream.Id:X8}{Media.AudioExport.Extension(format)}", output => Media.AudioExport.Write(output, bytes, awc, stream, format, cancellationToken));
            any = true;
        }

        return any;
    }

    private static bool WriteModel(IByteSource archive, ArchiveIndex index, ArchiveEntry entry, ExportOptions options, Writer writer, string stem, CancellationToken cancellationToken)
    {
        ResourceData data = ResourceAssembler.Assemble(archive, index, entry, cancellationToken);
        if (ModelResource.TryRead(data, options.Names) is not { } models)
        {
            return false;
        }

        bool any = false;
        foreach (DrawableInfo drawable in models.Drawables)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (drawable.Lods.Count == 0)
            {
                continue;
            }

            // The most detailed level. A lone drawable named like its entry keeps the entry's name.
            Model model = models.Decode(drawable, drawable.Lods.Min(), options.Names, options.Tiling, options.TexturePixelsToDecode, options.TextureLookup);
            string name = models.Drawables.Count == 1 && drawable.ShortName == entry.Label ? stem : $"{stem}_{drawable.ShortName}";
            WriteModelFile(model, name, options, writer);
            any = true;
        }

        return any;
    }

    private static void WriteModelFile(Model model, string stem, ExportOptions options, Writer writer)
    {
        // With a shared folder, the textures are written there once and the model refers to them.
        string extension = ModelExtension(options.Models);
        TextureFiles? Shared() => options.SharedTextures?.For(model, Path.GetDirectoryName(writer.FullPath(stem + extension))!);
        switch (options.Models)
        {
            case ModelFileFormat.Fbx:
                writer.Write(stem + extension, stream => ModelExport.WriteFbx(model, stream, null, Shared()));
                break;
            case ModelFileFormat.Obj:
                writer.WriteMany(stem + extension, path => ModelExport.WriteObj(model, path, Shared()));
                break;
            default:
                writer.Write(stem + extension, stream => ModelExport.WriteGlb(model, stream, null, Shared()));
                break;
        }
    }

    private static void WriteTexture(ITextureSource source, TextureInfo texture, string stem, ExportOptions options, Writer writer)
    {
        if (options.Textures == TextureFileFormat.Png)
        {
            writer.Write(stem + ".png", stream => TextureExport.WritePng(stream, source, texture, 0, options.Tiling));
        }
        else
        {
            writer.Write(stem + ".dds", stream => TextureExport.WriteDds(stream, source, texture, options.Tiling));
        }
    }

    private static bool WriteTextures(IByteSource archive, ArchiveIndex index, ArchiveEntry entry, ExportOptions options, Writer writer, string folder, CancellationToken cancellationToken)
    {
        ResourceData data = ResourceAssembler.Assemble(archive, index, entry, cancellationToken);
        if (ResourceTextures.Find(data).Textures is not { } textures)
        {
            return false;
        }

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool any = false;
        foreach (TextureInfo texture in textures.Textures)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!texture.CanDecode && options.Textures == TextureFileFormat.Png)
            {
                continue;
            }

            string name = SafePath.SanitizeSegment(texture.Name);
            for (int n = 2; !used.Add(name); n++)
            {
                name = $"{SafePath.SanitizeSegment(texture.Name)}_{n}";
            }

            WriteTexture(textures, texture, $"{folder}/{name}", options, writer);
            any = true;
        }

        return any;
    }

    private static bool WriteMetadata(IByteSource archive, ArchiveIndex index, ArchiveEntry entry, EntryDecoder decoder, ExportOptions options, Writer writer, string stem, CancellationToken cancellationToken)
    {
        DecodedMetadata? decoded;
        if (entry.Kind == FileKind.Resource)
        {
            decoded = MetadataDecoder.TryDecode(MetaResource.Assemble(archive, index, entry, cancellationToken), options.Names);
        }
        else
        {
            using var data = new MemoryStream();
            decoder.CopyTo(entry, data, cancellationToken);
            decoded = MetadataDecoder.TryDecode(data.ToArray(), options.Names);
        }

        if (decoded is null)
        {
            return false;
        }

        string extension = entry.Content == ContentKind.TextTable ? ".txt" : ".xml";
        writer.Write(stem + extension, stream =>
        {
            using var text = new StreamWriter(stream, leaveOpen: true);
            text.Write(decoded.Text);
        });
        return true;
    }

    /// <summary>Writes files under one folder: each under a temporary name first, skipping ones that exist unless told to overwrite.</summary>
    private sealed class Writer(string directory, bool overwrite)
    {
        public int Files { get; private set; }

        public int Skipped { get; private set; }

        /// <summary>Where a file under the folder goes.</summary>
        public string FullPath(string relativePath) => SafePath.Combine(directory, relativePath);

        /// <summary>Bytes of the files written.</summary>
        public long Bytes { get; private set; }

        public void Write(string relativePath, Action<Stream> write)
        {
            string path = SafePath.Combine(directory, relativePath);
            if (!overwrite && File.Exists(path))
            {
                Skipped++;
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string partial = path + ".partial";
            try
            {
                using (var stream = new FileStream(partial, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
                {
                    write(stream);
                    Bytes += stream.Length;
                }

                File.Move(partial, path, overwrite: true);
                Files++;
            }
            finally
            {
                if (File.Exists(partial))
                {
                    File.Delete(partial);
                }
            }
        }

        /// <summary>For formats that write several files beside the named one (OBJ, MTL, images).</summary>
        public void WriteMany(string relativePath, Func<string, IReadOnlyList<string>> write)
        {
            string path = SafePath.Combine(directory, relativePath);
            if (!overwrite && File.Exists(path))
            {
                Skipped++;
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            foreach (string written in write(path))
            {
                Files++;
                Bytes += new FileInfo(written).Length;
            }
        }
    }
}

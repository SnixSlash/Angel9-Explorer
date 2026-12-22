using System.Collections.Concurrent;
using Angel9.Core.IO;
using Angel9.Formats.Imaging;
using Angel9.Formats.Models;
using Angel9.Formats.Textures;

namespace Angel9.Formats.Export;

/// <summary>
/// One folder of PNG textures shared by every model a batch export writes: a texture many models
/// use (a pool texture on every building of a street) is decoded and written once, and the models
/// refer to it. Textures are told apart by what materials store (asset key, name hash or name)
/// with their size and format. Thread-safe; keeps only names in memory.
/// </summary>
/// <param name="written">Told the size of each file written, for counting.</param>
public sealed class SharedTextures(string directory, long maxPixels = 2048 * 2048, Action<long>? written = null)
{
    private readonly ConcurrentDictionary<(string Key, bool Normal), Lazy<string?>> _files = new();
    private readonly ConcurrentDictionary<string, byte> _names = new(StringComparer.OrdinalIgnoreCase);

    public string Directory { get; } = Path.GetFullPath(directory);

    /// <summary>Texture files used so far (written now or found from an earlier run).</summary>
    public int Count => _names.Count;

    /// <summary>
    /// The files for a model's materials, written now where they are not yet, as paths relative
    /// to <paramref name="modelFolder"/>. A texture that cannot be decoded gets no file.
    /// </summary>
    public TextureFiles For(Model model, string modelFolder)
    {
        var diffuse = new string?[model.Materials.Count];
        var normal = new string?[model.Materials.Count];
        for (int m = 0; m < model.Materials.Count; m++)
        {
            ModelMaterial material = model.Materials[m];
            diffuse[m] = Relative(File(material.Diffuse, material.DiffuseTexture, material.Image, normal: false), modelFolder);
            normal[m] = Relative(File(material.Normal, material.NormalTexture, material.NormalImage, normal: true), modelFolder);
        }

        return new TextureFiles(diffuse, normal);
    }

    private string? Relative(string? file, string modelFolder) =>
        file is null ? null : Path.GetRelativePath(modelFolder, Path.Combine(Directory, file)).Replace('\\', '/');

    /// <summary>The file name for one texture, written the first time it is asked for.</summary>
    private string? File(TextureRef? reference, StoredTexture? stored, ModelImage? image, bool normal)
    {
        if (stored is null && image is null)
        {
            return null;
        }

        TextureInfo? info = stored?.Texture;
        string identity = reference?.AssetKey is { } key ? $"k{key:X16}"
            : reference?.NameHash is { } hash ? $"h{hash:X8}"
            : reference?.Name is { Length: > 0 } name ? $"n{name.ToLowerInvariant()}"
            : info is not null ? $"t{info.Name}"
            : string.Empty;
        if (identity.Length == 0)
        {
            return null;
        }

        identity += info is not null ? $":{info.Width}x{info.Height}:{info.Format.Code}" : $":{image!.Width}x{image.Height}";
        Lazy<string?> file = _files.GetOrAdd((identity, normal), _ => new Lazy<string?>(() => Write(identity, reference, stored, image, normal)));
        return file.Value;
    }

    private string? Write(string identity, TextureRef? reference, StoredTexture? stored, ModelImage? image, bool normal)
    {
        // Named after the texture, with a short hash of what tells it apart: the same texture
        // gets the same file in a job resumed later, which then need not decode it again.
        string stem = SafePath.SanitizeSegment(reference?.Name ?? stored?.Texture.Name ?? reference?.ToString() ?? "texture");
        string name = $"{stem}_{Core.Hashing.XxHash64.Hash(System.Text.Encoding.UTF8.GetBytes(identity)) & 0xFFFFFF:x6}{(normal ? "_normal" : string.Empty)}.png";
        _names.TryAdd(name, 0);
        string path = Path.Combine(Directory, name);
        if (System.IO.File.Exists(path))
        {
            return name;
        }

        try
        {
            image ??= stored!.Decode(maxPixels);
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IOException or ObjectDisposedException)
        {
            return null;
        }

        byte[] rgba = normal ? ModelExport.ToOpenGlNormals(image) : image.Rgba;
        System.IO.Directory.CreateDirectory(Directory);
        string partial = path + $".{Environment.CurrentManagedThreadId}.partial";
        byte[] png = PngWriter.Encode(rgba, image.Width, image.Height);
        System.IO.File.WriteAllBytes(partial, png);
        System.IO.File.Move(partial, path, overwrite: true);
        written?.Invoke(png.LongLength);
        return name;
    }
}

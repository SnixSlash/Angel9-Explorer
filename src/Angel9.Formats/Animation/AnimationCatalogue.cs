using System.Security.Cryptography;
using System.Text;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.Compression;
using Angel9.Core.IO;
using Angel9.Formats.Models;
using Angel9.Formats.Resources;

namespace Angel9.Formats.Animation;

/// <summary>A clip dictionary in an archive.</summary>
/// <param name="EntryOffset">Its entry in the archive's index.</param>
/// <param name="Rig">What its animations were made for, from their names ("biped", "crb_flamingo_american_m_00"); null if unnamed.</param>
/// <param name="FirstClip">Its first clip in <see cref="AnimationCatalogue.Clips"/>.</param>
public sealed record CatalogueDictionary(long EntryOffset, string Name, string? Rig, int FirstClip, int ClipCount);

/// <summary>A clip in the catalogue.</summary>
/// <param name="Dictionary">Its dictionary in <see cref="AnimationCatalogue.Dictionaries"/>.</param>
/// <param name="BoneSet">The bones it moves, in <see cref="AnimationCatalogue.BoneSets"/>.</param>
public readonly record struct CatalogueClip(int Dictionary, string Name, float Duration, int BoneSet)
{
    public string ShortName => ClipDictionary.Shorten(Name, ".clip");
}

/// <summary>A clip that fits a skeleton.</summary>
/// <param name="Named">Its dictionary or rig shares a word with the model's name.</param>
public readonly record struct CatalogueMatch(AnimationCatalogue Catalogue, int Clip, SkeletonFit Fit, bool Named = false)
{
    public CatalogueClip Info => Catalogue.Clips[Clip];

    public CatalogueDictionary Dictionary => Catalogue.Dictionaries[Info.Dictionary];
}

/// <summary>Progress of a catalogue build: resources looked at, out of all that might be clip dictionaries.</summary>
public readonly record struct CatalogueProgress(int Done, int Total);

/// <summary>
/// The clip dictionaries of one archive: every clip with its length and the bones it moves, so
/// clips can be found for a skeleton without reading the archive again. Built by reading every
/// resource the scan could not name (clip dictionaries look like nothing it knows), first block
/// first, and cached by <see cref="AnimationCatalogueCache"/>.
/// </summary>
public sealed class AnimationCatalogue
{
    /// <summary>Changes whenever what a build finds changes, so older cached catalogues are not used.</summary>
    public const int Version = 1;

    private readonly Dictionary<long, int> _byOffset;

    public AnimationCatalogue(string archivePath, FileStamp stamp, IReadOnlyList<CatalogueDictionary> dictionaries, IReadOnlyList<CatalogueClip> clips, IReadOnlyList<uint[]> boneSets, int candidates, int failed)
    {
        ArchivePath = archivePath;
        Stamp = stamp;
        Dictionaries = dictionaries;
        Clips = clips;
        BoneSets = boneSets;
        Candidates = candidates;
        Failed = failed;
        _byOffset = new Dictionary<long, int>(dictionaries.Count);
        for (int i = 0; i < dictionaries.Count; i++)
        {
            _byOffset.TryAdd(dictionaries[i].EntryOffset, i);
        }
    }

    public string ArchivePath { get; }

    public FileStamp Stamp { get; }

    public IReadOnlyList<CatalogueDictionary> Dictionaries { get; }

    public IReadOnlyList<CatalogueClip> Clips { get; }

    /// <summary>Distinct sets of bone hashes, each sorted.</summary>
    public IReadOnlyList<uint[]> BoneSets { get; }

    /// <summary>Resources looked at.</summary>
    public int Candidates { get; }

    /// <summary>Resources that looked like clip dictionaries but could not be read.</summary>
    public int Failed { get; }

    /// <summary>The dictionary an entry holds, or null.</summary>
    public CatalogueDictionary? DictionaryAt(long entryOffset) => _byOffset.TryGetValue(entryOffset, out int i) ? Dictionaries[i] : null;

    /// <summary>
    /// Every clip that fits <paramref name="skeleton"/>: first those whose dictionary or rig
    /// shares a word with <paramref name="modelName"/> ("dog", "flamingo"), then the most similar
    /// (<see cref="SkeletonFit.Similarity"/>), then by dictionary and name.
    /// </summary>
    public IReadOnlyList<CatalogueMatch> Match(Skeleton skeleton, string? modelName = null) => Match([this], skeleton, modelName);

    /// <inheritdoc cref="Match(Skeleton, string?)"/>
    public static IReadOnlyList<CatalogueMatch> Match(IEnumerable<AnimationCatalogue> catalogues, Skeleton skeleton, string? modelName = null)
    {
        HashSet<string> words = Words(modelName);
        var matches = new List<CatalogueMatch>();
        foreach (AnimationCatalogue catalogue in catalogues)
        {
            var fits = new SkeletonFit[catalogue.BoneSets.Count];
            for (int s = 0; s < fits.Length; s++)
            {
                fits[s] = SkeletonFit.Of(catalogue.BoneSets[s], skeleton);
            }

            var dictionaryNamed = new bool[catalogue.Dictionaries.Count];
            for (int d = 0; d < dictionaryNamed.Length; d++)
            {
                CatalogueDictionary dictionary = catalogue.Dictionaries[d];
                dictionaryNamed[d] = words.Count > 0 && (Words(dictionary.Name).Overlaps(words) || Words(dictionary.Rig).Overlaps(words));
            }

            for (int c = 0; c < catalogue.Clips.Count; c++)
            {
                SkeletonFit fit = fits[catalogue.Clips[c].BoneSet];
                if (fit.Fits)
                {
                    matches.Add(new CatalogueMatch(catalogue, c, fit, dictionaryNamed[catalogue.Clips[c].Dictionary]));
                }
            }
        }

        matches.Sort((a, b) =>
        {
            int byName = b.Named.CompareTo(a.Named);
            if (byName != 0)
            {
                return byName;
            }

            // Coarse steps, so clips of one dictionary stay together.
            int bySimilarity = MathF.Round(b.Fit.Similarity * 20).CompareTo(MathF.Round(a.Fit.Similarity * 20));
            if (bySimilarity != 0)
            {
                return bySimilarity;
            }

            int byDictionary = string.CompareOrdinal(a.Dictionary.Name, b.Dictionary.Name);
            return byDictionary != 0 ? byDictionary : string.CompareOrdinal(a.Info.Name, b.Info.Name);
        });
        return matches;
    }

    /// <summary>The telling words of a name: "crm_dog_poodlestandard_f_00_body_00" gives dog, poodlestandard, body.</summary>
    internal static HashSet<string> Words(string? name)
    {
        var words = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (name is null)
        {
            return words;
        }

        foreach (string word in name.Split(['_', '@', '.', ' ', '/', ':', '-'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (word.Length >= 3 && !word.All(char.IsAsciiDigit) && !CommonWords.Contains(word))
            {
                words.Add(word);
            }
        }

        return words;
    }

    /// <summary>Words too common in model and clip names to tell anything.</summary>
    private static readonly HashSet<string> CommonWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "crm", "crb", "cra", "crc", "cri", "crf", "crr", "char", "ambient", "gameplay", "scripted", "body", "head", "default",
        "generic", "male", "female", "pack", "anim", "clip", "rsc", "lod", "hi", "mid", "standard", "poses", "creatures",
    };

    /// <summary>Reads every resource the scan left unnamed and catalogues the clip dictionaries among them.</summary>
    /// <param name="maxThreads">How many to read at once; 0 for half the cores.</param>
    public static AnimationCatalogue Build(
        IByteSource source,
        ArchiveIndex index,
        string archivePath,
        FileStamp stamp,
        IProgress<CatalogueProgress>? progress = null,
        CancellationToken cancellationToken = default,
        int maxThreads = 0)
    {
        ArchiveEntry[] candidates = [.. index.Entries.Where(IsCandidate)];
        var found = new (string Name, string? Rig, (string Name, float Duration, uint[] Bones)[] Clips)?[candidates.Length];
        int done = 0, failed = 0;
        var options = new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = maxThreads > 0 ? maxThreads : Math.Max(1, Environment.ProcessorCount / 2),
        };
        progress?.Report(new CatalogueProgress(0, candidates.Length));
        Parallel.For(0, candidates.Length, options, () => new ResourceReader(source), (i, _, reader) =>
        {
            try
            {
                found[i] = Read(reader, index, candidates[i], cancellationToken);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException)
            {
                Interlocked.Increment(ref failed);
            }

            if (Interlocked.Increment(ref done) % 512 == 0)
            {
                progress?.Report(new CatalogueProgress(done, candidates.Length));
            }

            return reader;
        }, _ => { });
        progress?.Report(new CatalogueProgress(candidates.Length, candidates.Length));

        var dictionaries = new List<CatalogueDictionary>();
        var clips = new List<CatalogueClip>();
        var sets = new List<uint[]>();
        var setIds = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < candidates.Length; i++)
        {
            if (found[i] is not { } dictionary)
            {
                continue;
            }

            int first = clips.Count;
            foreach ((string name, float duration, uint[] bones) in dictionary.Clips)
            {
                string key = Convert.ToBase64String(System.Runtime.InteropServices.MemoryMarshal.AsBytes(bones.AsSpan()));
                if (!setIds.TryGetValue(key, out int set))
                {
                    set = sets.Count;
                    sets.Add(bones);
                    setIds[key] = set;
                }

                clips.Add(new CatalogueClip(dictionaries.Count, name, duration, set));
            }

            dictionaries.Add(new CatalogueDictionary(candidates[i].Offset, dictionary.Name, dictionary.Rig, first, clips.Count - first));
        }

        return new AnimationCatalogue(archivePath, stamp, dictionaries, clips, sets, candidates.Length, failed);
    }

    /// <summary>Resources the scan could not name: clip dictionaries are among them.</summary>
    public static bool IsCandidate(ArchiveEntry entry) =>
        entry.Kind == FileKind.Resource && entry.Content is ContentKind.Other or ContentKind.NotChecked;

    /// <summary>"pack:/bird_large_land_q5@crb_flamingo_american_m_00@0@30_0.anim" names the rig "crb_flamingo_american_m_00".</summary>
    public static string? RigOf(string? animationName)
    {
        if (animationName is null)
        {
            return null;
        }

        string[] parts = animationName.Split('@');
        return parts.Length >= 3 && parts[1].Length > 0 ? parts[1] : null;
    }

    private static (string Name, string? Rig, (string, float, uint[])[] Clips)? Read(ResourceReader reader, ArchiveIndex index, ArchiveEntry root, CancellationToken cancellationToken)
    {
        // The root alone tells; most candidates are something else, and their first block is enough.
        ReadOnlySpan<byte> first = reader.ReadFirstBlock(root);
        if (first.Length < 0x80 || !ClipDictionary.LooksLikeOne(new ResourceData(first[..0x80].ToArray(), [])))
        {
            return null;
        }

        ClipDictionary dictionary = ClipDictionary.Read(ClipDictionary.Assemble(reader, index, root, cancellationToken));
        var clips = new (string, float, uint[])[dictionary.Clips.Count];
        for (int c = 0; c < clips.Length; c++)
        {
            ClipInfo clip = dictionary.Clips[c];
            uint[] bones = [.. clip.Bones];
            Array.Sort(bones);
            clips[c] = (clip.Name, clip.Duration, bones);
        }

        string? rig = dictionary.Animations.Select(a => RigOf(a.Name)).FirstOrDefault(r => r is not null);
        return (dictionary.Name, rig, clips);
    }
}

/// <summary>
/// Saved <see cref="AnimationCatalogue"/>s, one file per archive, kept like the scan cache: used
/// only while the archive's path, size and modification time match and the catalogue and
/// scanner versions are the same. Failing to read or write is never an error.
/// </summary>
public sealed class AnimationCatalogueCache(string directory)
{
    private const string Extension = ".e9anim";
    private const int FormatVersion = 1;
    private static ReadOnlySpan<byte> Magic => "E9AN"u8;

    public static string DefaultDirectory => Path.Combine(AppDataFolder.Root, "anim-cache");

    public string Directory { get; } = Path.GetFullPath(directory);

    /// <summary>The cached catalogue, or a fresh build that is then cached if the archive did not change meanwhile.</summary>
    public static AnimationCatalogue LoadOrBuild(
        FileByteSource archive,
        ArchiveIndex index,
        AnimationCatalogueCache? cache,
        out bool fromCache,
        IProgress<CatalogueProgress>? progress = null,
        CancellationToken cancellationToken = default,
        int maxThreads = 0)
    {
        string path = Path.GetFullPath(archive.Path);
        FileStamp? before = TryStamp(archive);
        if (cache is not null && before is { } stamp && cache.TryLoad(path, stamp) is { } cached)
        {
            fromCache = true;
            return cached;
        }

        fromCache = false;
        AnimationCatalogue catalogue = AnimationCatalogue.Build(archive, index, path, before ?? default, progress, cancellationToken, maxThreads);
        if (cache is not null && before is { } start && index.IsComplete && TryStamp(archive) == start)
        {
            cache.TrySave(catalogue);
        }

        return catalogue;
    }

    public AnimationCatalogue? TryLoad(string archivePath, FileStamp stamp)
    {
        string archive = Path.GetFullPath(archivePath);
        string file = FileFor(archive);
        try
        {
            if (!File.Exists(file))
            {
                return null;
            }

            byte[] data = File.ReadAllBytes(file);
            AnimationCatalogue? catalogue = Parse(data, archive, stamp, out bool damaged);
            if (damaged)
            {
                TryDelete(file);
            }

            return catalogue;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        catch (Exception ex) when (ex is EndOfStreamException or FormatException or ArgumentException or InvalidDataException or IndexOutOfRangeException)
        {
            TryDelete(file);
            return null;
        }
    }

    public bool TrySave(AnimationCatalogue catalogue)
    {
        string file = FileFor(Path.GetFullPath(catalogue.ArchivePath));
        string partial = $"{file}.{Guid.NewGuid():N}.partial";
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            File.WriteAllBytes(partial, Serialize(catalogue));
            File.Move(partial, file, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(partial);
            return false;
        }
    }

    private string FileFor(string fullArchivePath)
    {
        string key = OperatingSystem.IsWindows() ? fullArchivePath.ToUpperInvariant() : fullArchivePath;
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return Path.Combine(Directory, Convert.ToHexStringLower(hash.AsSpan(0, 16)) + Extension);
    }

    private static byte[] Serialize(AnimationCatalogue catalogue)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(Magic);
            writer.Write(FormatVersion);
            writer.Write(AnimationCatalogue.Version);
            writer.Write(CarvingScanner.Version);
            writer.Write(catalogue.ArchivePath);
            writer.Write(catalogue.Stamp.Length);
            writer.Write(catalogue.Stamp.LastWriteTimeUtc.Ticks);
            writer.Write(catalogue.Candidates);
            writer.Write(catalogue.Failed);
            writer.Write7BitEncodedInt(catalogue.BoneSets.Count);
            foreach (uint[] set in catalogue.BoneSets)
            {
                writer.Write7BitEncodedInt(set.Length);
                foreach (uint bone in set)
                {
                    writer.Write(bone);
                }
            }

            writer.Write7BitEncodedInt(catalogue.Dictionaries.Count);
            foreach (CatalogueDictionary dictionary in catalogue.Dictionaries)
            {
                writer.Write(dictionary.EntryOffset);
                writer.Write(dictionary.Name);
                writer.Write(dictionary.Rig ?? string.Empty);
                writer.Write7BitEncodedInt(dictionary.ClipCount);
                for (int c = dictionary.FirstClip; c < dictionary.FirstClip + dictionary.ClipCount; c++)
                {
                    CatalogueClip clip = catalogue.Clips[c];
                    writer.Write(clip.Name);
                    writer.Write(clip.Duration);
                    writer.Write7BitEncodedInt(clip.BoneSet);
                }
            }
        }

        stream.Write(BitConverter.GetBytes(Adler32.Compute(stream.GetBuffer().AsSpan(0, (int)stream.Length))));
        return stream.ToArray();
    }

    private static AnimationCatalogue? Parse(byte[] data, string archive, FileStamp stamp, out bool damaged)
    {
        damaged = true;
        if (data.Length < Magic.Length + sizeof(uint) || !data.AsSpan().StartsWith(Magic))
        {
            return null;
        }

        int bodyLength = data.Length - sizeof(uint);
        if (Adler32.Compute(data.AsSpan(0, bodyLength)) != BitConverter.ToUInt32(data, bodyLength))
        {
            return null;
        }

        damaged = false;
        using var reader = new BinaryReader(new MemoryStream(data, Magic.Length, bodyLength - Magic.Length), Encoding.UTF8);
        if (reader.ReadInt32() != FormatVersion
            || reader.ReadInt32() != AnimationCatalogue.Version
            || reader.ReadInt32() != CarvingScanner.Version
            || !string.Equals(reader.ReadString(), archive, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            || reader.ReadInt64() != stamp.Length
            || reader.ReadInt64() != stamp.LastWriteTimeUtc.Ticks)
        {
            return null;
        }

        int candidates = reader.ReadInt32(), failed = reader.ReadInt32();
        var sets = new uint[Count(reader, bodyLength)][];
        for (int s = 0; s < sets.Length; s++)
        {
            sets[s] = new uint[Count(reader, bodyLength)];
            for (int b = 0; b < sets[s].Length; b++)
            {
                sets[s][b] = reader.ReadUInt32();
            }
        }

        var dictionaries = new CatalogueDictionary[Count(reader, bodyLength)];
        var clips = new List<CatalogueClip>();
        for (int d = 0; d < dictionaries.Length; d++)
        {
            long offset = reader.ReadInt64();
            string name = reader.ReadString(), rig = reader.ReadString();
            int count = Count(reader, bodyLength), first = clips.Count;
            for (int c = 0; c < count; c++)
            {
                string clipName = reader.ReadString();
                float duration = reader.ReadSingle();
                int set = reader.Read7BitEncodedInt();
                if ((uint)set >= sets.Length)
                {
                    throw new InvalidDataException("A cached clip names a bone set that is not there.");
                }

                clips.Add(new CatalogueClip(d, clipName, duration, set));
            }

            dictionaries[d] = new CatalogueDictionary(offset, name, rig.Length == 0 ? null : rig, first, count);
        }

        return new AnimationCatalogue(archive, stamp, dictionaries, clips, sets, candidates, failed);
    }

    private static int Count(BinaryReader reader, int limit)
    {
        int count = reader.Read7BitEncodedInt();
        return count >= 0 && count <= limit ? count : throw new InvalidDataException("A cached count is out of range.");
    }

    private static FileStamp? TryStamp(FileByteSource archive)
    {
        try
        {
            FileStamp stamp = FileStamp.Of(archive.Path);
            return stamp.Length == archive.Length ? stamp : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

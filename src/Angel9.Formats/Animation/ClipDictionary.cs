// Clip dictionary, clip and animation layouts follow rage9-re's docs/ANIM_FORMAT.md and anim.rs
// (MIT OR Apache-2.0; facts re-implemented here, no code taken), checked on the game's anim.rpf.

using Angel9.Formats.Resources;

namespace Angel9.Formats.Animation;

/// <summary>What kind of value a track holds. Other values occur (3, in facial clips) and are kept as read.</summary>
public enum TrackFormat : byte
{
    Quaternion = 0,
    Vector3 = 2,
    Float = 4,
}

/// <summary>One animated value: a bone's rotation or position, or a named float.</summary>
/// <param name="Bone">joaat of the bone's lower-case name; 0 for the mover (the character's root motion).</param>
/// <param name="Type">joaat of what the track drives (<see cref="TrackTypes"/>).</param>
public readonly record struct AnimationTrack(uint Bone, uint Type, TrackFormat Format)
{
    public int Components => Format switch
    {
        TrackFormat.Vector3 => 3,
        TrackFormat.Float => 1,
        _ => 4,
    };
}

/// <summary>Track types: joaat of lower-case names (rage9-re lists most; bone scale and facial translation were matched here).</summary>
public static class TrackTypes
{
    public const uint BoneRotation = 0x98E1750C;
    public const uint BoneTranslation = 0xF791A95F;
    public const uint BoneScale = 0x7AAA9F60;
    public const uint GenericControl = 0x2DEEFADD;
    public const uint GenericTranslation = 0xF5C3A5B6;
    public const uint CameraTranslation = 0x6DDEF121;
    public const uint FirstPersonCameraWeight = 0x60D0644C;
    public const uint FacialTranslation = 0x364D3BDB;
    public const uint FacialRotation = 0xAC5B95D8;

    // The mover's (bone 0's) tracks: names from SixNG (facts only), their hashes checked here.
    public const uint MoverAbsoluteTranslation = 0x7E58C0A0;
    public const uint MoverAbsoluteRotation = 0x103CA38A;
    public const uint MoverRotationFromInitialOrientation = 0xBD8D191D;
    public const uint MoverDeltaTranslation = 0x70977DD5;
    public const uint MoverDeltaRotation = 0x70D27729;
    public const uint FootCyclePhase = 0xAF65CA97;

    /// <summary>A readable name for a track type, or its hash.</summary>
    public static string Name(uint type) => type switch
    {
        BoneRotation => "bone rotation",
        BoneTranslation => "bone translation",
        BoneScale => "bone scale",
        GenericControl => "generic control",
        GenericTranslation => "generic translation",
        CameraTranslation => "camera translation",
        FirstPersonCameraWeight => "first-person camera weight",
        FacialTranslation => "facial translation",
        FacialRotation => "facial rotation",
        MoverAbsoluteTranslation => "mover translation",
        MoverAbsoluteRotation => "mover rotation",
        MoverRotationFromInitialOrientation => "mover rotation from the start",
        MoverDeltaTranslation => "mover translation step",
        MoverDeltaRotation => "mover rotation step",
        FootCyclePhase => "foot cycle phase",
        _ => $"0x{type:X8}",
    };
}

/// <summary>
/// One animation (crAnimation): frames of tracks, stored in blocks of compressed channels.
/// Decode it with <see cref="Decode"/>.
/// </summary>
/// <remarks>
/// +0x20 u16 flags, +0x24 u16 frames, +0x26 u16 frames per block, +0x28 f32 duration, +0x2C a
/// hash, +0x30 name pointer, +0x48 largest block size, +0x50 block pointers, +0x58 u16 block
/// count, +0x60 tracks (12 bytes: u32 bone, u32 type, u32 format), +0x68 u16 track count.
/// </remarks>
public sealed class ClipAnimation
{
    public const int MaxTracks = 8192;
    public const int MaxFrames = 65535;
    public const int MaxBlocks = 4096;

    private readonly ResourceData _resource;
    private readonly int[] _blocks;

    private ClipAnimation(ResourceData resource, int offset, string? name, int frames, int framesPerBlock, float duration, AnimationTrack[] tracks, int[] blocks)
    {
        _resource = resource;
        Offset = offset;
        Name = name;
        Frames = frames;
        FramesPerBlock = framesPerBlock;
        Duration = duration;
        Tracks = tracks;
        _blocks = blocks;
    }

    /// <summary>Where it is in the system part.</summary>
    public int Offset { get; }

    /// <summary>"pack:/bird_large_land_q5@crb_flamingo_american_m_00@0@30_0.anim", if stored.</summary>
    public string? Name { get; }

    public int Frames { get; }

    public int FramesPerBlock { get; }

    /// <summary>Seconds.</summary>
    public float Duration { get; }

    public IReadOnlyList<AnimationTrack> Tracks { get; }

    public int BlockCount => _blocks.Length;

    /// <summary>The bones it moves: hashes of bones with a rotation or translation track.</summary>
    public IEnumerable<uint> Bones => Tracks.Where(t => t.Type is TrackTypes.BoneRotation or TrackTypes.BoneTranslation).Select(t => t.Bone).Distinct();

    /// <summary>Decodes every frame of every track.</summary>
    /// <exception cref="InvalidDataException">A block does not decode.</exception>
    public AnimationFrames Decode() => AnimationBlocks.Decode(_resource, this, _blocks);

    internal static ClipAnimation Read(ResourceData r, int a)
    {
        r.SystemOffset(ResourceData.SystemBase + (ulong)a, 0x70);
        int frames = r.U16(a + 0x24), perBlock = r.U16(a + 0x26);
        float duration = r.F32(a + 0x28);
        int trackCount = r.U16(a + 0x68), blockCount = r.U16(a + 0x58);
        if (frames < 1 || perBlock < 1 || !float.IsFinite(duration) || duration < 0 || duration > 1e5f
            || trackCount > MaxTracks || blockCount is < 1 or > MaxBlocks)
        {
            throw new InvalidDataException($"The animation at 0x{a:X} has {frames} frames, {trackCount} tracks and {blockCount} blocks.");
        }

        var tracks = new AnimationTrack[trackCount];
        if (trackCount > 0)
        {
            int at = r.Pointer(a + 0x60, trackCount * 12);
            for (int t = 0; t < trackCount; t++)
            {
                uint format = r.U32(at + (t * 12) + 8);
                if (format > byte.MaxValue)
                {
                    throw new InvalidDataException($"Track {t} has format {format}.");
                }

                tracks[t] = new AnimationTrack(r.U32(at + (t * 12)), r.U32(at + (t * 12) + 4), (TrackFormat)format);
            }
        }

        int list = r.Pointer(a + 0x50, blockCount * 8);
        var blocks = new int[blockCount];
        for (int b = 0; b < blockCount; b++)
        {
            blocks[b] = r.Pointer(list + (b * 8), 0x20);
        }

        return new ClipAnimation(r, a, ClipDictionary.String(r, r.U64(a + 0x30)), frames, perBlock, duration, tracks, blocks);
    }
}

/// <summary>One stretch of an animation a clip plays.</summary>
/// <param name="Start">Seconds into the animation where the clip starts.</param>
/// <param name="End">Seconds into the animation where it ends.</param>
/// <param name="Rate">Playback speed (1 = as stored).</param>
public sealed record ClipPart(ClipAnimation Animation, float Start, float End, float Rate);

/// <summary>A clip: a named piece of one or more animations, played together.</summary>
/// <param name="Name">"pack:/idle.clip", if stored; else the hash.</param>
/// <param name="Duration">Seconds.</param>
public sealed record ClipInfo(uint Hash, string Name, float Duration, IReadOnlyList<ClipPart> Parts)
{
    /// <summary>The name without "pack:/" and ".clip".</summary>
    public string ShortName => ClipDictionary.Shorten(Name, ".clip");

    /// <summary>Every bone any of its animations moves.</summary>
    public IEnumerable<uint> Bones => Parts.SelectMany(p => p.Animation.Bones).Distinct();
}

/// <summary>
/// A clip dictionary (crClipDictionary): clips by hash, and the animations they play.
/// </summary>
/// <remarks>
/// Root: +0x38 name pointer (and u16 length), +0x48 the clip map's buckets, +0x50 u16 bucket
/// count, +0x70 animation dictionaries, +0x78 u16 their count. A map node is u32 key, u32 the
/// dictionary's hash, a pointer to the clip at +8 and to the next node at +0x10. Clip: +0x20 u32
/// type (2 seen), +0x28 name, +0x58 u32 hash, +0x68 a list of parts (+0 pointer, +8 u16 count;
/// parts 0x38 bytes: animation pointer, hash at +8, start +0x28, end +0x2C, rate +0x30),
/// +0x78 f32 duration.
/// </remarks>
public sealed class ClipDictionary
{
    public const int MaxBuckets = 65535;
    public const int MaxClips = 100_000;
    private const int PartBytes = 0x38;

    private ClipDictionary(string name, IReadOnlyList<ClipInfo> clips, IReadOnlyList<ClipAnimation> animations, IReadOnlyList<string> notes)
    {
        Name = name;
        Clips = clips;
        Animations = animations;
        Notes = notes;
    }

    /// <summary>"gameplay@creatures@air@bird@flamingo@land@idle@variation@idle_f".</summary>
    public string Name { get; }

    /// <summary>Sorted by name.</summary>
    public IReadOnlyList<ClipInfo> Clips { get; }

    /// <summary>Every animation the clips play, once each.</summary>
    public IReadOnlyList<ClipAnimation> Animations { get; }

    /// <summary>Clips that could not be read, and the like.</summary>
    public IReadOnlyList<string> Notes { get; }

    /// <summary>
    /// Puts a clip dictionary back together. About one in seven in anim.rpf store their second
    /// (last) system block uncompressed, filling the gap up to the next zlib stream, as some
    /// metadata resources do; carving finds only the first block, so that gap is read as stored.
    /// </summary>
    /// <returns>The resource over the reader's buffers, valid until it reads again.</returns>
    /// <exception cref="InvalidDataException">The data does not fit the layout.</exception>
    public static ResourceData Assemble(ResourceReader reader, Angel9.Core.Archives.ArchiveIndex index, Angel9.Core.Archives.ArchiveEntry root, CancellationToken cancellationToken = default)
    {
        ResourceData data = reader.Read(index, root, includeGraphics: false, cancellationToken);
        if (reader.GraphicsStart < 0 && reader.SystemBlocks >= 2)
        {
            try
            {
                data = reader.ReadStoredSystemBlock(index);
            }
            catch (InvalidDataException)
            {
                // No gap to take: read what there is.
            }
        }

        return data;
    }

    /// <summary>
    /// <see cref="Assemble(ResourceReader, Angel9.Core.Archives.ArchiveIndex, Angel9.Core.Archives.ArchiveEntry, CancellationToken)"/>
    /// for one resource, as arrays the caller may keep.
    /// </summary>
    public static ResourceData Assemble(Angel9.Core.IO.IByteSource archive, Angel9.Core.Archives.ArchiveIndex index, Angel9.Core.Archives.ArchiveEntry root, CancellationToken cancellationToken = default)
    {
        ResourceData data = Assemble(new ResourceReader(archive), index, root, cancellationToken);
        return new ResourceData(data.System.ToArray(), data.Graphics.ToArray(), data.Notes);
    }

    /// <summary>True if the root looks like a clip dictionary's (cheap: reads the root only).</summary>
    public static bool LooksLikeOne(ResourceData r)
    {
        if (r.System.Length < 0x80 || r.U64(0) != 0)
        {
            return false;
        }

        ulong name = r.U64(0x38), buckets = r.U64(0x48);
        int bucketCount = r.U16(0x50);
        return ResourceData.IsSystemPointer(name) && ResourceData.IsSystemPointer(buckets) && bucketCount is > 0 and <= MaxBuckets
            && r.U16(0x40) is > 0 and < 1024 && (r.U64(0x70) == 0 || ResourceData.IsSystemPointer(r.U64(0x70)));
    }

    /// <summary>Reads a clip dictionary, or returns null if the resource is not one.</summary>
    public static ClipDictionary? TryRead(ResourceData r)
    {
        try
        {
            return LooksLikeOne(r) ? Read(r) : null;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// <exception cref="InvalidDataException">The root or every clip is unreadable.</exception>
    public static ClipDictionary Read(ResourceData r)
    {
        string name = String(r, r.U64(0x38)) ?? throw new InvalidDataException("The clip dictionary has no name.");
        int bucketCount = r.U16(0x50);
        int buckets = r.Pointer(0x48, bucketCount * 8);
        var clips = new List<ClipInfo>();
        var animations = new Dictionary<int, ClipAnimation>();
        var problems = new List<string>();
        var visited = new HashSet<int>();
        for (int b = 0; b < bucketCount; b++)
        {
            ulong node = r.U64(buckets + (b * 8));
            while (ResourceData.IsSystemPointer(node))
            {
                int n = r.SystemOffset(node, 0x18);
                if (!visited.Add(n) || clips.Count >= MaxClips)
                {
                    break; // a loop, or more than any dictionary holds
                }

                try
                {
                    clips.Add(ReadClip(r, r.Pointer(n + 8, 0x80), r.U32(n), animations));
                }
                catch (InvalidDataException ex)
                {
                    problems.Add($"clip 0x{r.U32(n):X8}: {ex.Message}");
                }

                node = r.U64(n + 0x10);
            }
        }

        if (clips.Count == 0 && problems.Count > 0)
        {
            throw new InvalidDataException($"No clip in {name} could be read. First: {problems[0]}");
        }

        List<string> notes = problems.Count == 0 ? [] : [$"{problems.Count} clips could not be read. First: {problems[0]}"];
        clips.Sort((x, y) => string.CompareOrdinal(x.Name, y.Name));
        return new ClipDictionary(name, clips, [.. animations.Values.OrderBy(a => a.Offset)], notes);
    }

    private static ClipInfo ReadClip(ResourceData r, int clip, uint key, Dictionary<int, ClipAnimation> animations)
    {
        string? name = String(r, r.U64(clip + 0x28));
        float duration = r.F32(clip + 0x78);
        var parts = new List<ClipPart>();
        ulong holder = r.U64(clip + 0x68);
        if (ResourceData.IsSystemPointer(holder))
        {
            int h = r.SystemOffset(holder, 0x10);
            int count = r.U16(h + 8);
            if (count is > 0 and <= 64 && ResourceData.IsSystemPointer(r.U64(h)))
            {
                int list = r.Pointer(h, count * PartBytes);
                for (int p = 0; p < count; p++)
                {
                    int part = list + (p * PartBytes);
                    ulong pointer = r.U64(part);
                    if (!ResourceData.IsSystemPointer(pointer))
                    {
                        continue;
                    }

                    int a = r.SystemOffset(pointer, 0x70);
                    if (!animations.TryGetValue(a, out ClipAnimation? animation))
                    {
                        animation = ClipAnimation.Read(r, a);
                        animations[a] = animation;
                    }

                    float start = r.F32(part + 0x28), end = r.F32(part + 0x2C), rate = r.F32(part + 0x30);
                    if (!float.IsFinite(start) || !float.IsFinite(end) || end < start)
                    {
                        (start, end) = (0, animation.Duration);
                    }

                    parts.Add(new ClipPart(animation, start, end, float.IsFinite(rate) && rate > 0 ? rate : 1));
                }
            }
        }

        if (parts.Count == 0)
        {
            throw new InvalidDataException("It plays no animation.");
        }

        if (!float.IsFinite(duration) || duration <= 0)
        {
            duration = parts.Max(p => (p.End - p.Start) / p.Rate);
        }

        return new ClipInfo(key, name ?? $"0x{key:X8}", duration, parts);
    }

    internal static string? String(ResourceData r, ulong pointer)
    {
        if (!ResourceData.IsSystemPointer(pointer))
        {
            return null;
        }

        try
        {
            string text = r.CString(r.SystemOffset(pointer), 512);
            return text.Length == 0 ? null : text;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>"pack:/idle.clip" becomes "idle".</summary>
    public static string Shorten(string name, string extension)
    {
        string shown = name.StartsWith("pack:/", StringComparison.OrdinalIgnoreCase) ? name[6..] : name;
        return shown.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? shown[..^extension.Length] : shown;
    }
}

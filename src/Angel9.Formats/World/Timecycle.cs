using System.Globalization;
using System.Numerics;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.IO;
using Angel9.Formats.Naming;

namespace Angel9.Formats.World;

/// <summary>
/// One weather's timecycle: plain XML in common.rpf (<c>timecycle_keyframe_data</c>), each
/// variable a run of values at the keyframe hours that <c>time_data</c> lists (13 of them on
/// the full game: 0, 4, 5, 6, 7, 9, 12, 16, 18, 19, 20, 21 and 22). The GLOBAL region is read;
/// values between keyframes are taken linearly (the game eases some samples; that is not modelled).
/// </summary>
public sealed class Timecycle
{
    /// <summary>Where the Sunny keyframes and the time samples were on the full game.</summary>
    public const long KnownSunnyOffset = 0x41C000, KnownTimeDataOffset = 0x1B1000;

    /// <summary>The keyframe hours when no <c>time_data</c> is found (those of the full game).</summary>
    public static readonly float[] DefaultHours = [0, 4, 5, 6, 7, 9, 12, 16, 18, 19, 20, 21, 22];

    private readonly Dictionary<string, float[]> _values;

    private Timecycle(string name, float[] hours, Dictionary<string, float[]> values)
    {
        Name = name;
        Hours = hours;
        _values = values;
    }

    /// <summary>The cycle's name ("Sunny").</summary>
    public string Name { get; }

    /// <summary>The keyframe hours, rising.</summary>
    public IReadOnlyList<float> Hours { get; }

    /// <summary>Variables in the GLOBAL region.</summary>
    public int Count => _values.Count;

    /// <summary>Reads keyframes (and the time samples, if given).</summary>
    /// <exception cref="InvalidDataException">The XML is not a timecycle, or its values do not match the hours.</exception>
    public static Timecycle Parse(string keyframes, string? timeData = null)
    {
        float[] hours = DefaultHours;
        try
        {
            if (timeData is not null)
            {
                XElement samples = XDocument.Parse(timeData).Root ?? throw new InvalidDataException("The time data is empty.");
                float[] read = [.. samples.Elements("sample").Select(s => float.Parse((string?)s.Attribute("hour") ?? "", CultureInfo.InvariantCulture))];
                if (read.Length > 0)
                {
                    hours = read;
                }
            }

            XElement root = XDocument.Parse(keyframes).Root ?? throw new InvalidDataException("The keyframes are empty.");
            if (root.Name.LocalName != "timecycle_keyframe_data" || root.Element("cycle") is not { } cycle)
            {
                throw new InvalidDataException("This is not timecycle keyframe data.");
            }

            XElement region = cycle.Elements("region").FirstOrDefault(r => (string?)r.Attribute("name") == "GLOBAL")
                ?? cycle.Elements("region").FirstOrDefault() ?? throw new InvalidDataException("The cycle has no region.");
            var values = new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase);
            foreach (XElement variable in region.Elements())
            {
                string[] parts = variable.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != hours.Length)
                {
                    continue;
                }

                values[variable.Name.LocalName] = [.. parts.Select(p => float.Parse(p, CultureInfo.InvariantCulture))];
            }

            return new Timecycle((string?)cycle.Attribute("name") ?? "", hours, values);
        }
        catch (Exception ex) when (ex is XmlException or FormatException or OverflowException)
        {
            throw new InvalidDataException($"The timecycle cannot be read: {ex.Message}", ex);
        }
    }

    /// <summary>Whether the cycle has the variable.</summary>
    public bool Has(string variable) => _values.ContainsKey(variable);

    /// <summary>A variable at an hour (taken modulo 24), between the keyframes either side; <paramref name="otherwise"/> if it is missing.</summary>
    public float Value(string variable, float hours, float otherwise = 0)
    {
        if (!_values.TryGetValue(variable, out float[]? keys))
        {
            return otherwise;
        }

        float h = ((hours % 24) + 24) % 24;
        IReadOnlyList<float> at = Hours;
        int next = 0;
        while (next < at.Count && at[next] <= h)
        {
            next++;
        }

        // Before the first sample or after the last, it runs from the last to the first across midnight.
        int previous = (next - 1 + at.Count) % at.Count;
        next %= at.Count;
        float from = at[previous], to = at[next];
        float span = ((to - from) + 24) % 24;
        float t = span <= 0 ? 0 : (((h - from) + 24) % 24) / span;
        return float.Lerp(keys[previous], keys[next], t);
    }

    /// <summary>A colour from three variables, <paramref name="prefix"/>_r, _g and _b.</summary>
    public Vector3 Color(string prefix, float hours, float otherwise = 1) =>
        new(Value(prefix + "_r", hours, otherwise), Value(prefix + "_g", hours, otherwise), Value(prefix + "_b", hours, otherwise));

    /// <summary>
    /// The cycle named <paramref name="cycle"/> in a game's common.rpf, with its time samples
    /// (looked for where they were on the full game first, then among the archive's XML); null
    /// if there is none.
    /// </summary>
    public static Timecycle? Find(string commonArchive, ScanCache? scanCache, string cycle = "Sunny", CancellationToken cancellationToken = default)
    {
        using var source = new FileByteSource(commonArchive);
        ArchiveIndex index = ArchiveIndexer.Load(source, scanCache, namer: new ContentNamer()).Index;
        var decoder = new EntryDecoder(source);
        string cycleTag = $"<cycle name=\"{cycle}\"";
        string? keyframes = null, timeData = null;
        IEnumerable<ArchiveEntry> candidates = index.Entries
            .Where(e => e.Kind is FileKind.Xml or FileKind.ZlibStream or FileKind.Unknown)
            .OrderBy(e => e.Offset is KnownSunnyOffset or KnownTimeDataOffset ? 0 : 1);
        foreach (ArchiveEntry entry in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (entry.Chunks.Length == 0)
                {
                    continue;
                }

                ReadOnlySpan<byte> first = decoder.DecodeChunk(entry.Chunks[0]);
                string head = Encoding.UTF8.GetString(first[..Math.Min(4096, first.Length)]);
                bool isKeyframes = keyframes is null && head.Contains("<timecycle_keyframe_data", StringComparison.Ordinal) && head.Contains(cycleTag, StringComparison.OrdinalIgnoreCase);
                bool isTimeData = timeData is null && head.Contains("<time_data", StringComparison.Ordinal);
                if (!isKeyframes && !isTimeData)
                {
                    continue;
                }

                using var bytes = new MemoryStream();
                decoder.CopyTo(entry, bytes, cancellationToken);
                string text = Encoding.UTF8.GetString(bytes.GetBuffer(), 0, (int)bytes.Length);
                if (isKeyframes)
                {
                    keyframes = text;
                }
                else
                {
                    timeData = text;
                }

                if (keyframes is not null && timeData is not null)
                {
                    break;
                }
            }
            catch (InvalidDataException)
            {
                // Not this one.
            }
        }

        return keyframes is null ? null : Parse(keyframes, timeData);
    }
}

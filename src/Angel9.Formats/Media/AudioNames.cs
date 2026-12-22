// How radio streams are named follows GTA-VI-RadioSimulator (stations and song titles from the
// text tables, TRACKID markers) and AWC_from_RPF9_Extractor (the station, track list and track
// objects of the audio config), both MIT; see THIRD-PARTY-NOTICES.md. Checked on the full game.

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Angel9.Core;
using Angel9.Core.Archives;
using Angel9.Core.Hashing;
using Angel9.Core.IO;
using Angel9.Formats.Metadata;

namespace Angel9.Formats.Media;

/// <summary>What a stream is called, and where it belongs.</summary>
/// <param name="Station">The radio station (or venue, or show) whose track list holds it.</param>
/// <param name="Category">The track list's kind: music, advert, ident, talk…</param>
/// <param name="Source">Where the name came from: "song table", "config", "config string".</param>
public sealed record AudioName(string Title, string? Artist = null, string? Station = null, string? Category = null, string Source = "")
{
    /// <summary>"Artist – Title", the title alone, or for an untitled track its station and kind ("Flash FM, ident").</summary>
    public string Display => Title.Length == 0 ? string.Join(", ", new[] { Station, Category is "other" ? null : Category }.Where(s => !string.IsNullOrEmpty(s)))
        : string.IsNullOrEmpty(Artist) ? Title : $"{Artist} – {Title}";
}

/// <summary>A song inside a DJ mix, at a time into the mix.</summary>
public sealed record RadioMixTrack(double At, string Artist, string Title);

/// <summary>A track of a station: a stream in a container of audio.rpf.</summary>
public sealed record RadioTrack(uint Stream, long Container, string Category, AudioName Name, double Seconds, IReadOnlyList<RadioMixTrack> Mix);

/// <summary>A radio station (or a venue's playlist) and its tracks, in the config's order.</summary>
public sealed record RadioStation(uint Hash, string Name, IReadOnlyList<RadioTrack> Tracks);

/// <summary>Counts of what was named, for reporting.</summary>
public sealed record AudioNameStats(int Streams, int Named, int Rows, int RowsNamed, int RowsTitled, int ChannelRows, int ChannelRowsNamed, int Containers, int ContainersNamed, int TrackIdStreams, int Songs, int Stations, int TextTables);

/// <summary>
/// Names for the streams and containers of audio.rpf. Radio stations, their track lists and
/// tracks come from the audio config (the metadata files at the start of audio.rpf): each track
/// names its sound, whose "simple sound" holds the stream's 32-bit hash (its low 29 bits are the
/// stream id), and a title object with the artists. Station names come from the text tables of
/// data.rpf, keyed by the station object's name hash. A stream's TRACKID marker gives a track
/// number n, whose artist and title the song table keeps as joaat("&lt;n&gt;a") and joaat("&lt;n&gt;s").
/// Multi-channel streams the config does not reach are named from the config's strings when one
/// hashes to their id (few ids, so chance matches are rare).
/// </summary>
public sealed class AudioNames
{
    /// <summary>Changes whenever what is built would.</summary>
    public const int Version = 1;

    private const uint StreamMask = 0x1FFF_FFFF;
    private const int MaxTrackNumber = 100_000;
    private const byte TypeListOfLists = 2, TypeArtist = 7, TypeTitle = 12, TypeTrack = 15, TypeStation = 16, TypeTrackList = 17;
    private const byte SoundWrapper = 8, SoundSimple = 12;

    private static readonly string[] CategoryNames =
    [
        "music", "music_night", "music_bed", "music_dj2", "music_b", "advert", "ident", "ident_night", "ident_b", "ident_to_ads",
        "identfromads", "identfromnews", "identfromtalk", "talk", "talk_night", "showintro", "showintro_night", "showintro_dj2",
        "showoutro", "showoutro_night", "showoutro_dj2", "news", "weather", "djsolo", "to_ad", "to_news", "dj_banter",
        "dj_banter_night", "dj_banter_story", "dj_banter_welcome", "dj_banter_to_ads", "dj_banter_from_ads", "dj_banter_from_news",
    ];

    // Three more categories, as AWC_from_RPF9_Extractor names them (their own names are not known).
    private static readonly Dictionary<uint, string> Categories = CategoryNames.ToDictionary(c => Joaat.HashName("radio_track_category_" + c))
        .Concat([new(0xF8BF94E8, "segment"), new(0x20E2BCB0, "segment"), new(0x35224942, "music_night2")])
        .ToDictionary();

    // The talk shows of the two talk stations: their streams are named "<prefix>_<show>_ep<e>_pt<p>"
    // (as AWC_from_RPF9_Extractor found; facts only).
    private static readonly (string Prefix, string Key, string Title)[] TalkShows =
    [
        ("wktt", "bastion", "The Richard Bastion Show"), ("wktt", "hitthebricks", "Hit the Bricks"),
        ("thewipe", "askdrnita", "Ask Dr. Nita"), ("thewipe", "elotrolado", "El Otro Lado"), ("thewipe", "shegotassets", "She Got Assets"),
    ];

    // Kept in capitals when an all-capitals name is made readable.
    private static readonly HashSet<string> Capitals = new(StringComparer.Ordinal) { "DJ", "MC", "FM", "TV", "UK", "USA", "NYC", "LA", "II", "III", "IV", "R&B", "ASAP", "A$AP", "OG", "YG", "BG", "UGK", "OT", "RJD2" };
    private static readonly uint TrackIdMarker = Joaat.HashName("trackid");
    private static readonly Regex Tags = new(@"~fo\|[^~]*~|~fo~|~[a-z]~", RegexOptions.Compiled);

    public Dictionary<uint, AudioName> Streams { get; init; } = [];

    /// <summary>A readable label per container, by its offset in audio.rpf.</summary>
    public Dictionary<long, string> Containers { get; init; } = [];

    public List<RadioStation> Stations { get; init; } = [];

    public AudioNameStats? Stats { get; init; }

    public AudioName? Find(uint stream) => Streams.TryGetValue(stream & StreamMask, out AudioName? name) ? name : null;

    /// <summary>Builds the names from audio.rpf and, when given, data.rpf (for station names and the song table).</summary>
    public static AudioNames Build(IByteSource audio, ArchiveIndex audioIndex, IByteSource? data, ArchiveIndex? dataIndex, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        progress?.Report("Reading the text tables of data.rpf…");
        (Dictionary<uint, string> text, int tables) = data is not null && dataIndex is not null ? ReadText(data, dataIndex, cancellationToken) : ([], 0);
        Dictionary<int, (string Artist, string Title)> songs = Songs(text);

        progress?.Report("Reading the audio config…");
        List<AudioMetaFile> files = AudioConfig.Read(audio, audioIndex, cancellationToken);
        AudioMetaFile? game = files.OrderByDescending(f => f.Names.Count(n => f.Get(n) is { Length: > 64 } d && d[0] == TypeStation)).FirstOrDefault();
        var walker = game is null ? null : new ConfigWalker(game, files, text);
        walker?.WalkAll();

        progress?.Report("Reading the AWC headers…");
        ArchiveEntry[] containers = [.. audioIndex.Entries.Where(e => e.Kind == FileKind.Audio)];
        var located = new ConcurrentDictionary<uint, long>();
        var channelRows = new ConcurrentDictionary<uint, long>();
        var rowIds = new ConcurrentBag<uint>();
        var parents = new ConcurrentDictionary<uint, long>();
        var trackNumbers = new ConcurrentDictionary<uint, List<(double At, int Number)>>();
        var wanted = walker?.Tracks.Select(t => t.Stream).ToHashSet() ?? [];
        Parallel.ForEach(containers, new ParallelOptions { CancellationToken = cancellationToken }, entry =>
        {
            IByteSource bytes = StoredMedia.Bytes(audio, entry);
            if (AwcContainer.TryRead(bytes, [AwcContainer.StreamFormatChunk]) is not { } awc)
            {
                return;
            }

            foreach (AwcStream stream in awc.Streams)
            {
                located.TryAdd(stream.Id, entry.Offset);
                if (stream.Substream is not null)
                {
                    channelRows.TryAdd(stream.Id, entry.Offset);
                    rowIds.Add(stream.Id);
                }
                else if (stream.IsMultiChannel)
                {
                    parents.TryAdd(stream.Id, entry.Offset);
                }

                if ((stream.Substream is not null || wanted.Contains(stream.Id)) && stream.Find(AwcContainer.MarkersChunk) is { Size: > 0 and < (1 << 20) } chunk)
                {
                    byte[] markers = new byte[chunk.Size];
                    bytes.Read(chunk.Offset, markers);
                    int rate = stream.Format?.Codec == AwcContainer.OpusCodec || stream.Substream is not null ? AwcAudio.OpusRate : Math.Max(1, stream.Format?.SampleRate ?? AwcAudio.OpusRate);
                    var found = AwcContainer.ReadMarkers(markers)
                        .Where(m => m.Type == TrackIdMarker && m.FloatValue is > 0 and < MaxTrackNumber)
                        .Select(m => (m.Sample / (double)rate, (int)m.FloatValue))
                        .ToList();
                    if (found.Count > 0)
                    {
                        trackNumbers.TryAdd(stream.Id, found);
                    }
                }
            }
        });

        progress?.Report("Naming…");
        var names = new Dictionary<uint, AudioName>();
        foreach (ConfigTrack track in walker?.Tracks ?? [])
        {
            if (!names.TryGetValue(track.Stream, out AudioName? have) || (have.Station is null && track.Station is not null))
            {
                names[track.Stream] = new AudioName(Pretty(track.Title), track.Artists, track.Station, track.Category, "config");
            }
        }

        var mixes = new Dictionary<uint, List<RadioMixTrack>>();
        foreach ((uint stream, List<(double At, int Number)> marks) in trackNumbers)
        {
            int[] numbers = [.. marks.Select(m => m.Number).Distinct()];
            names.TryGetValue(stream, out AudioName? config);
            if (numbers.Length == 1 && songs.TryGetValue(numbers[0], out (string Artist, string Title) song) && song.Title.Length > 0)
            {
                names[stream] = new AudioName(song.Title, song.Artist.Length > 0 ? song.Artist : config?.Artist, config?.Station, config?.Category, "song table");
            }
            else if (numbers.Length > 1)
            {
                List<RadioMixTrack> mix = [.. marks.OrderBy(m => m.At).DistinctBy(m => m.Number)
                    .Where(m => songs.ContainsKey(m.Number))
                    .Select(m => new RadioMixTrack(m.At, songs[m.Number].Artist, songs[m.Number].Title))];
                if (mix.Count > 1)
                {
                    mixes[stream] = mix;
                    names[stream] = config is { Title.Length: > 0 } && config.Source == "config"
                        ? config with { Title = $"{config.Title} (mix of {mix.Count} songs)" }
                        : new AudioName($"Mix of {mix.Count} songs", null, config?.Station, config?.Category, "song table");
                }
            }
        }

        // Talk-show parts, named by the pattern of their stream names.
        foreach ((string prefix, string key, string title) in TalkShows)
        {
            for (int episode = 1; episode <= 40; episode++)
            {
                for (int part = 1; part <= 30; part++)
                {
                    uint id = Joaat.HashName($"{prefix}_{key}_ep{episode}_pt{part}") & StreamMask;
                    if (located.ContainsKey(id) && (!names.TryGetValue(id, out AudioName? have) || have.Title.Length == 0))
                    {
                        names[id] = new AudioName($"{title}, episode {episode}, part {part}", null, have?.Station, have?.Category ?? "talk", "stream name");
                    }
                }
            }
        }

        // Multi-channel streams the config does not reach: its strings, when one hashes to the id.
        var unnamed = new HashSet<uint>(channelRows.Keys.Concat(parents.Keys).Where(id => id != 0 && !names.ContainsKey(id)));
        foreach (AudioMetaFile file in files)
        {
            foreach (string word in Words(file.Bytes))
            {
                uint id = Joaat.HashName(word) & StreamMask;
                if (unnamed.Remove(id))
                {
                    names[id] = new AudioName(word.ToLowerInvariant(), Source: "config string");
                }
            }
        }

        var labels = new Dictionary<long, string>();
        foreach (IGrouping<long, uint> container in channelRows.Concat(parents).GroupBy(p => p.Value, p => p.Key))
        {
            string[] named = [.. container.Select(id => names.TryGetValue(id, out AudioName? n) ? n.Display : null).OfType<string>().Distinct()];
            if (named.Length > 0)
            {
                labels[container.Key] = named.Length == 1 ? named[0] : $"{named[0]} +{named.Length - 1}";
            }
        }

        // Plain streams the config names (adverts, idents, DJ lines on a station) label their container when it holds only them.
        foreach (IGrouping<long, uint> container in located.Where(p => !labels.ContainsKey(p.Value)).GroupBy(p => p.Value, p => p.Key))
        {
            AudioName[] named = [.. container.Select(id => names.TryGetValue(id, out AudioName? n) ? n : null).OfType<AudioName>()];
            if (named.Length > 0)
            {
                string first = named[0].Station is { } station && named.All(n => n.Station == station) ? $"{station} {named[0].Category}" : named[0].Display;
                labels[container.Key] = named.Length == 1 ? named[0].Display : $"{first} ({named.Length} named)";
            }
        }

        var stations = new List<RadioStation>();
        foreach ((uint hash, string station) in walker?.StationNames ?? [])
        {
            RadioTrack[] tracks = [.. walker!.Tracks.Where(t => t.StationHash == hash && located.ContainsKey(t.Stream))
                .DistinctBy(t => (t.Stream, t.Category))
                .Select(t => new RadioTrack(t.Stream, located[t.Stream], t.Category, names.GetValueOrDefault(t.Stream) ?? new AudioName(Pretty(t.Title), t.Artists, station, t.Category),
                    0, mixes.TryGetValue(t.Stream, out List<RadioMixTrack>? mix) ? mix : []))];
            if (tracks.Length > 0)
            {
                stations.Add(new RadioStation(hash, station, tracks));
            }
        }

        stations.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return new AudioNames
        {
            Streams = names,
            Containers = labels,
            Stations = stations,
            Stats = new AudioNameStats(
                located.Count, names.Count(n => located.ContainsKey(n.Key)), rowIds.Count, rowIds.Count(names.ContainsKey), rowIds.Count(id => names.TryGetValue(id, out AudioName? n) && n.Title.Length > 0), channelRows.Count, channelRows.Keys.Count(names.ContainsKey),
                containers.Length, labels.Count, trackNumbers.Count, songs.Count, stations.Count, tables),
        };
    }

    /// <summary>Every string of every text table, by the joaat of its label; the first table (in archive order) wins.</summary>
    public static (Dictionary<uint, string> Text, int Tables) ReadText(IByteSource data, ArchiveIndex index, CancellationToken cancellationToken = default)
    {
        ArchiveEntry[] candidates = [.. index.Entries.Where(e => e.Content is ContentKind.TextTable or ContentKind.Metadata).OrderBy(e => e.Offset)];
        var tables = new Dictionary<uint, string>?[candidates.Length];
        Parallel.For(0, candidates.Length, new ParallelOptions { CancellationToken = cancellationToken }, i =>
        {
            try
            {
                if (MetaResource.TryRead(MetaResource.Assemble(data, index, candidates[i], cancellationToken)) is { } document && TextTable.IsTextTable(document))
                {
                    tables[i] = TextTable.TryReadKeyed(document);
                }
            }
            catch (InvalidDataException)
            {
                // Not a readable table: it adds nothing.
            }
        });
        var text = new Dictionary<uint, string>();
        int count = 0;
        foreach (Dictionary<uint, string>? table in tables)
        {
            if (table is null)
            {
                continue;
            }

            count++;
            foreach ((uint key, string value) in table)
            {
                text.TryAdd(key, value);
            }
        }

        return (text, count);
    }

    /// <summary>The song table: artist and title per track number.</summary>
    public static Dictionary<int, (string Artist, string Title)> Songs(IReadOnlyDictionary<uint, string> text)
    {
        var songs = new Dictionary<int, (string Artist, string Title)>();
        for (int n = 0; n < MaxTrackNumber; n++)
        {
            bool hasTitle = text.TryGetValue(Joaat.HashName($"{n}s"), out string? title);
            bool hasArtist = text.TryGetValue(Joaat.HashName($"{n}a"), out string? artist);
            if (hasTitle || hasArtist)
            {
                songs[n] = (Readable(Clean(artist)), Clean(title));
            }
        }

        return songs;
    }

    /// <summary>A text table string without its formatting tags.</summary>
    public static string Clean(string? text) => text is null ? string.Empty : Tags.Replace(text, string.Empty).Trim();

    /// <summary>"TINA TURNER FT. DJ X" as "Tina Turner ft. DJ X"; text with lower-case letters as it is.</summary>
    public static string Readable(string text)
    {
        if (text.Length == 0 || text.Any(char.IsLower))
        {
            return text;
        }

        return string.Join(' ', text.Split(' ').Select(word =>
            Capitals.Contains(word) || word.Length == 1 && !char.IsLetter(word[0]) ? word
            : word is "FT." or "FT" or "FEAT." or "FEAT" or "VS." or "VS" or "X" or "AND" ? word.ToLowerInvariant()
            : Pretty(word)));
    }

    /// <summary>"DONT_CHART" as "Dont Chart"; other text as it is.</summary>
    public static string Pretty(string text)
    {
        if (text.Length == 0 || text.Any(char.IsLower))
        {
            return text;
        }

        var builder = new StringBuilder(text.Length);
        bool start = true;
        foreach (char c in text.Replace('_', ' '))
        {
            builder.Append(start ? char.ToUpperInvariant(c) : char.ToLowerInvariant(c));
            start = !char.IsLetter(c) && c != '\'';
        }

        return builder.ToString();
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(new CacheFile(Version, this)));
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>Names saved by <see cref="Save"/>, or null if the file is missing, unreadable or from another version.</summary>
    public static AudioNames? Load(string path)
    {
        try
        {
            return File.Exists(path) && JsonSerializer.Deserialize<CacheFile>(File.ReadAllText(path)) is { Version: Version } file ? file.Names : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Latin-1 words of three or more letters, digits and underscores: identifiers the config keeps as text.</summary>
    private static HashSet<string> Words(ReadOnlySpan<byte> bytes)
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        int start = -1;
        for (int i = 0; i <= bytes.Length; i++)
        {
            bool word = i < bytes.Length && (char.IsAsciiLetterOrDigit((char)bytes[i]) || bytes[i] is (byte)'_' or (byte)'.' or (byte)'/' or (byte)'-');
            if (word && start < 0)
            {
                start = i;
            }
            else if (!word && start >= 0)
            {
                if (i - start is >= 3 and <= 96)
                {
                    words.Add(Encoding.Latin1.GetString(bytes[start..i]));
                }

                start = -1;
            }
        }

        return words;
    }

    private sealed record CacheFile(int Version, AudioNames Names);

    /// <summary>A track the config lists: its stream, title and artists, and the list it is in.</summary>
    private sealed record ConfigTrack(uint Stream, string Title, string? Artists, uint StationHash, string? Station, string Category);

    /// <summary>Walks the stations of the config's game file down to their tracks' streams.</summary>
    private sealed class ConfigWalker(AudioMetaFile game, List<AudioMetaFile> files, IReadOnlyDictionary<uint, string> text)
    {
        private readonly HashSet<uint> _seenLists = [];
        private AudioMetaFile? _sounds;

        public List<ConfigTrack> Tracks { get; } = [];

        /// <summary>Stations with a name in the text tables, in config order.</summary>
        public List<(uint Hash, string Name)> StationNames { get; } = [];

        public void WalkAll()
        {
            uint[] stations = [.. game.Names.Where(n => game.Get(n) is { Length: > 64 } d && d[0] == TypeStation)];
            _sounds = FindSounds(stations);
            foreach (uint hash in stations)
            {
                string? name = text.TryGetValue(hash, out string? found) && Clean(found) is { Length: > 0 } clean && clean.Any(char.IsLetter) ? clean : null;
                if (name is not null)
                {
                    StationNames.Add((hash, name));
                }

                ReadOnlySpan<byte> station = game.Get(hash);
                uint lists = U32(station, 60);
                for (uint k = 0; k < Math.Min(lists, 256u) && 64 + (12 * k) + 4 <= station.Length; k++)
                {
                    Walk(U32(station, (int)(64 + (12 * k))), hash, name, "other", 0);
                }
            }

            // Track lists no station holds (podcasts, venues' lists).
            foreach (uint hash in game.Names.Where(n => game.Get(n) is { Length: > 76 } d && d[0] == TypeTrackList))
            {
                if (!_seenLists.Contains(hash))
                {
                    WalkObject(hash, 0, null, "other", 0);
                }
            }
        }

        private AudioMetaFile? FindSounds(uint[] stations)
        {
            var wanted = new HashSet<uint>();
            foreach (uint hash in stations.Take(40))
            {
                ReadOnlySpan<byte> station = game.Get(hash);
                for (uint k = 0; k < Math.Min(U32(station, 60), 64u) && 64 + (12 * k) + 4 <= station.Length; k++)
                {
                    ReadOnlySpan<byte> list = game.Follow(U32(station, (int)(64 + (12 * k))));
                    if (list.Length < 76 || list[0] != TypeTrackList)
                    {
                        continue;
                    }

                    for (uint i = 0; i < Math.Min(U32(list, 72), 64u) && 76 + (4 * i) + 4 <= list.Length; i++)
                    {
                        ReadOnlySpan<byte> track = game.Follow(U32(list, (int)(76 + (4 * i))));
                        if (track.Length >= 16 && track[0] == TypeTrack && game.HashAt(U32(track, 12)) is { } sound)
                        {
                            wanted.Add(sound);
                        }
                    }
                }
            }

            return files.OrderByDescending(f => wanted.Count(f.Contains)).FirstOrDefault(f => wanted.Any(f.Contains));
        }

        private void Walk(uint reference, uint station, string? stationName, string category, int depth)
        {
            if (game.HashAt(reference) is { } hash)
            {
                WalkObject(hash, station, stationName, category, depth);
            }
        }

        private void WalkObject(uint hash, uint station, string? stationName, string category, int depth)
        {
            ReadOnlySpan<byte> d = game.Get(hash);
            if (d.Length < 12 || depth > 8)
            {
                return;
            }

            switch (d[0])
            {
                case TypeTrack when d.Length >= 16:
                    if (_sounds is not null && game.HashAt(U32(d, 12)) is { } sound && Wave(_sounds, sound) is { } wave)
                    {
                        (string title, string? artists) = Title(d.Length >= 20 ? U32(d, 16) : AudioMetaFile.None);
                        Tracks.Add(new ConfigTrack(wave & StreamMask, title, artists, station, stationName, category));
                    }

                    break;
                case TypeListOfLists:
                    for (uint k = 0; k < Math.Min(U32(d, 8), 1024u) && 12 + (4 * k) + 4 <= d.Length; k++)
                    {
                        Walk(U32(d, (int)(12 + (4 * k))), station, stationName, category, depth + 1);
                    }

                    break;
                case TypeTrackList when d.Length >= 76:
                    _seenLists.Add(hash);
                    if (game.HashAt(U32(d, 8)) is { } kind)
                    {
                        category = Categories.TryGetValue(kind, out string? known) ? known : "other";
                    }

                    if (U32(d, 68) != AudioMetaFile.None)
                    {
                        Walk(U32(d, 68), station, stationName, category, depth + 1);
                    }

                    for (uint k = 0; k < Math.Min(U32(d, 72), 4096u) && 76 + (4 * k) + 4 <= d.Length; k++)
                    {
                        Walk(U32(d, (int)(76 + (4 * k))), station, stationName, category, depth + 1);
                    }

                    break;
            }
        }

        /// <summary>The title and artists of a title object, or empty.</summary>
        private (string Title, string? Artists) Title(uint reference)
        {
            ReadOnlySpan<byte> d = reference == AudioMetaFile.None ? [] : game.Follow(reference);
            if (d.Length < 13 || d[0] != TypeTitle)
            {
                return (string.Empty, null);
            }

            var artists = new List<string>();
            if (d.Length >= 100)
            {
                for (uint k = 0; k < Math.Min(U32(d, 96), 16u) && 104 + (8 * k) <= d.Length; k++)
                {
                    ReadOnlySpan<byte> artist = game.Follow(U32(d, (int)(100 + (8 * k))));
                    if (artist.Length > 5 && artist[0] == TypeArtist)
                    {
                        artists.Add(Pretty(CString(artist[5..])));
                    }
                }
            }

            return (CString(d[12..Math.Min(d.Length, 96)]), artists.Count > 0 ? string.Join(", ", artists) : null);
        }

        /// <summary>The stream hash of a track's sound: a wrapper (type 8) whose last reference is a simple sound (type 12) ending in bank hash, stream hash, two bytes, a count and that many references.</summary>
        private static uint? Wave(AudioMetaFile sounds, uint hash)
        {
            ReadOnlySpan<byte> d = sounds.Get(hash);
            if (d.Length < 5 || d[0] != SoundWrapper || d[^5] != 1)
            {
                return null;
            }

            d = sounds.Follow(U32(d, d.Length - 4));
            if (d.Length < 11 || d[0] != SoundSimple)
            {
                return null;
            }

            for (int count = 8; count >= 0; count--)
            {
                int p = d.Length - 1 - (4 * count);
                if (p < 10 || d[p] != count)
                {
                    continue;
                }

                bool references = true;
                for (int i = 0; i < count && references; i++)
                {
                    references = sounds.HashAt(U32(d, p + 1 + (4 * i))) is not null;
                }

                if (references)
                {
                    return U32(d, p - 6);
                }
            }

            return null;
        }

        private static string CString(ReadOnlySpan<byte> bytes)
        {
            int end = bytes.IndexOf((byte)0);
            return Encoding.Latin1.GetString(end >= 0 ? bytes[..end] : bytes).Trim();
        }
    }

    private static uint U32(ReadOnlySpan<byte> d, int at) => at >= 0 && at + 4 <= d.Length ? BinaryPrimitives.ReadUInt32LittleEndian(d[at..]) : 0;
}

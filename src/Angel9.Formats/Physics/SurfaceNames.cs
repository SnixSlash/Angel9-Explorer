using System.Collections.Frozen;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;

namespace Angel9.Formats.Physics;

/// <summary>A surface's colour group, for the legend and the colours.</summary>
public enum SurfaceGroup
{
    Unnamed,
    Default,
    Road,
    Paved,
    Brick,
    Grass,
    Plants,
    Dirt,
    Sand,
    Gravel,
    Rock,
    Wood,
    Metal,
    Glass,
    Water,
    Plastic,
    Fabric,
    Snow,
    Other,
}

/// <summary>
/// Names collision surfaces. A polygon's material stores only a surface id: 18 + the ELF hash
/// of the material's name (as the game's material list writes it, upper case) modulo 32749
/// (GTA6-Asset-Info, GPL, facts only; checked on the full install, see docs/format-notes.md).
/// The names come from the game's own material list in common.rpf; a name is kept only when
/// its id is the one asked about, so a wrong name can only come from a hash collision.
/// </summary>
public sealed partial class SurfaceNames
{
    public const int Modulus = 32749;
    public const int FirstId = 18;

    private readonly FrozenDictionary<ushort, string> _names;

    public SurfaceNames(IEnumerable<string> names)
    {
        var map = new Dictionary<ushort, string>();
        foreach (string name in names)
        {
            ushort id = IdOf(name);
            map.TryAdd(id, name);
        }

        _names = map.ToFrozenDictionary();
    }

    public static SurfaceNames Empty { get; } = new([]);

    public int Count => _names.Count;

    /// <summary>The surface id a material name hashes to.</summary>
    public static ushort IdOf(string name)
    {
        uint h = 0;
        foreach (byte c in Encoding.ASCII.GetBytes(name))
        {
            h = (h << 4) + c;
            uint g = h & 0xF000_0000;
            if (g != 0)
            {
                h ^= g >> 24;
            }

            h &= ~g;
        }

        return (ushort)(FirstId + (h % Modulus));
    }

    /// <summary>The material's name, or null if no known name hashes to the id.</summary>
    public string? Find(ushort id) => _names.GetValueOrDefault(id);

    /// <summary>The name, or the id as <c>surface 0x1C31</c>.</summary>
    public string NameOf(ushort id) => Find(id) ?? $"surface 0x{id:X4}";

    /// <summary>
    /// Every material name in a material list's text: the <c>&lt;name&gt;</c> of each item, upper
    /// case letters, digits and underscores. Other XML with name elements may come along; the ids
    /// keep only names that matter.
    /// </summary>
    public static IEnumerable<string> Harvest(string text)
    {
        foreach (Match match in NameElement().Matches(text))
        {
            yield return match.Groups[1].Value;
        }
    }

    /// <summary>The colour group of a surface, from words in its name.</summary>
    public static SurfaceGroup GroupOf(string? name)
    {
        if (name is null)
        {
            return SurfaceGroup.Unnamed;
        }

        bool Has(params string[] words) => words.Any(w => name.Contains(w, StringComparison.Ordinal));
        return name switch
        {
            "DEFAULT" => SurfaceGroup.Default,
            _ when Has("WATER", "CORAL", "SEAWEED", "ALGAE", "PERIPHYTON") => SurfaceGroup.Water,
            _ when Has("TARMAC", "ROAD", "ASPHALT", "TAR_") => SurfaceGroup.Road,
            _ when Has("GRASS", "LAWN", "TURF") => SurfaceGroup.Grass,
            _ when Has("LEAVES", "LEAF", "BUSH", "TWIG", "PINE", "PLANT", "TREE", "BARK", "HEDGE", "VEG", "CACTUS", "MULCH", "MOSS", "REED") => SurfaceGroup.Plants,
            _ when Has("SAND", "SHELL") => SurfaceGroup.Sand,
            _ when Has("GRAVEL", "BALLAST", "PEBBLE") => SurfaceGroup.Gravel,
            _ when Has("DIRT", "MUD", "SOIL", "CLAY", "QUICKSAND", "TERRAIN") => SurfaceGroup.Dirt,
            _ when Has("ROCK", "STONE", "CLIFF", "BOULDER", "MARBLE", "GRANITE") => SurfaceGroup.Rock,
            _ when Has("BRICK", "TILE", "CERAMIC", "TERRACOTTA", "ROOF") => SurfaceGroup.Brick,
            _ when Has("CONCRETE", "PAVING", "PAVEMENT", "CEMENT", "PLASTER", "STUCCO", "CURB", "KERB") => SurfaceGroup.Paved,
            _ when Has("WOOD", "TIMBER", "PLYWOOD", "PALLET") => SurfaceGroup.Wood,
            _ when Has("METAL", "STEEL", "IRON", "ALUMIN", "CHAIN", "TIN", "COPPER", "BRASS") => SurfaceGroup.Metal,
            _ when Has("GLASS", "WINDOW") => SurfaceGroup.Glass,
            _ when Has("PLASTIC", "RUBBER", "POLY", "FIBREGLASS", "FIBERGLASS") => SurfaceGroup.Plastic,
            _ when Has("FABRIC", "CARPET", "CLOTH", "LEATHER", "CUSHION", "FOAM", "MATTRESS", "RUG") => SurfaceGroup.Fabric,
            _ when Has("SNOW", "ICE") => SurfaceGroup.Snow,
            _ => SurfaceGroup.Other,
        };
    }

    public static string DisplayName(SurfaceGroup group) => group switch
    {
        SurfaceGroup.Unnamed => "Unnamed surfaces",
        SurfaceGroup.Default => "Default",
        SurfaceGroup.Road => "Roads",
        SurfaceGroup.Paved => "Concrete and paving",
        SurfaceGroup.Brick => "Brick and tiles",
        SurfaceGroup.Grass => "Grass",
        SurfaceGroup.Plants => "Plants and leaves",
        SurfaceGroup.Dirt => "Dirt and mud",
        SurfaceGroup.Sand => "Sand",
        SurfaceGroup.Gravel => "Gravel",
        SurfaceGroup.Rock => "Rock and stone",
        SurfaceGroup.Wood => "Wood",
        SurfaceGroup.Metal => "Metal",
        SurfaceGroup.Glass => "Glass",
        SurfaceGroup.Water => "Water and seabed",
        SurfaceGroup.Plastic => "Plastic and rubber",
        SurfaceGroup.Fabric => "Fabric",
        SurfaceGroup.Snow => "Snow and ice",
        _ => "Other named surfaces",
    };

    /// <summary>The group's colour, sRGB 0xRRGGBB.</summary>
    public static uint GroupColor(SurfaceGroup group) => group switch
    {
        SurfaceGroup.Default => 0xB4AFC8,
        SurfaceGroup.Road => 0x55595F,
        SurfaceGroup.Paved => 0xB2B0A6,
        SurfaceGroup.Brick => 0xB4623F,
        SurfaceGroup.Grass => 0x5DB04A,
        SurfaceGroup.Plants => 0x2F7D3A,
        SurfaceGroup.Dirt => 0x8E6A43,
        SurfaceGroup.Sand => 0xDCC48C,
        SurfaceGroup.Gravel => 0x9C9282,
        SurfaceGroup.Rock => 0x75685E,
        SurfaceGroup.Wood => 0xA8733A,
        SurfaceGroup.Metal => 0x7D97B5,
        SurfaceGroup.Glass => 0x82D8EC,
        SurfaceGroup.Water => 0x3A7FDA,
        SurfaceGroup.Plastic => 0xA874C8,
        SurfaceGroup.Fabric => 0xD08EAE,
        SurfaceGroup.Snow => 0xE4EEF6,
        SurfaceGroup.Other => 0xC9B86A,
        _ => 0xE05AA0,
    };

    /// <summary>
    /// A surface's colour, sRGB 0xRRGGBB: its group's, a little lighter or darker per surface so
    /// neighbouring surfaces of one group can be told apart.
    /// </summary>
    public uint ColorOf(ushort id)
    {
        uint baseColor = GroupColor(GroupOf(Find(id)));
        uint mix = (uint)id * 2654435761u;
        float shade = 0.82f + (((mix >> 24) & 0xFF) / 255f * 0.36f);
        if (Find(id) is null)
        {
            // Unnamed: a hue of its own per id, so different unnamed surfaces still differ.
            var hsv = new Vector3((mix >> 8) % 360, 0.55f, 0.85f);
            return Hsv(hsv);
        }

        return Scale(baseColor, shade);
    }

    /// <summary>A colour as RGBA with red in the low byte (vertex colours).</summary>
    public static uint ToRgba(uint rgb, byte alpha = 255) => ((rgb >> 16) & 0xFF) | (rgb & 0xFF00) | ((rgb & 0xFF) << 16) | ((uint)alpha << 24);

    private static uint Scale(uint rgb, float factor)
    {
        uint C(int shift) => (uint)Math.Clamp((int)MathF.Round(((rgb >> shift) & 0xFF) * factor), 0, 255);
        return (C(16) << 16) | (C(8) << 8) | C(0);
    }

    private static uint Hsv(Vector3 hsv)
    {
        float h = hsv.X / 60f;
        float c = hsv.Z * hsv.Y;
        float x = c * (1 - MathF.Abs((h % 2) - 1));
        (float r, float g, float b) = (int)h switch
        {
            0 => (c, x, 0f),
            1 => (x, c, 0f),
            2 => (0f, c, x),
            3 => (0f, x, c),
            4 => (x, 0f, c),
            _ => (c, 0f, x),
        };
        float m = hsv.Z - c;
        return ((uint)((r + m) * 255) << 16) | ((uint)((g + m) * 255) << 8) | (uint)((b + m) * 255);
    }

    [GeneratedRegex(@"<name>\s*([A-Z][A-Z0-9_]{1,63})\s*</name>")]
    private static partial Regex NameElement();
}

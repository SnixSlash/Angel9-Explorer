using System.Numerics;
using Angel9.Formats.Models;
using Angel9.Formats.Physics;

namespace Angel9.Formats.Navigation;

/// <summary>What the flags of a navmesh polygon say it is, as far as the census could tell.</summary>
public enum NavKind
{
    Water,
    WaterEdge,
    Road,
    RoadBit8,
    BesideRoad,
    Steep,
    OpenGround,
    SmallPieces,
    Other,
}

/// <summary>
/// The polygon flags (the word at +0x18) read as kinds. Checked on the full install against
/// the road graph and the sea (docs/format-notes.md → Navmeshes): bit 19 lies at sea level on
/// 99.7% of polygons; bit 13 on a road's centre line 10 times as often as other polygons; bit 27
/// beside roads 3 times as often; bits 11 and 15 are steep; bit 12 flat open ground. The rest are
/// shown by bit, unnamed.
/// </summary>
public static class NavFlags
{
    public const int WaterBit = 19;
    public const int RoadBit = 13;
    public const int BesideRoadBit = 27;
    public const int OpenGroundBit = 12;
    public const int SmallBit = 25;

    public static bool Has(uint flags, int bit) => (flags & (1u << bit)) != 0;

    /// <summary>The kind a polygon is drawn as: the first that fits, in the order of <see cref="NavKind"/>.</summary>
    public static NavKind KindOf(uint flags) => flags switch
    {
        _ when Has(flags, WaterBit) => NavKind.Water,
        _ when Has(flags, 17) || Has(flags, 18) => NavKind.WaterEdge,
        _ when Has(flags, RoadBit) => NavKind.Road,
        _ when Has(flags, 8) => NavKind.RoadBit8,
        _ when Has(flags, BesideRoadBit) => NavKind.BesideRoad,
        _ when Has(flags, 11) || Has(flags, 15) => NavKind.Steep,
        _ when Has(flags, OpenGroundBit) => NavKind.OpenGround,
        _ when Has(flags, SmallBit) => NavKind.SmallPieces,
        _ => NavKind.Other,
    };

    public static long GroupOf(in NavPolygon polygon) => (long)KindOf(polygon.Flags);

    public static string NameOf(long group) => (NavKind)group switch
    {
        NavKind.Water => "Water",
        NavKind.WaterEdge => "Water's edge",
        NavKind.Road => "Road",
        NavKind.RoadBit8 => "Wide road pieces",
        NavKind.BesideRoad => "Beside roads",
        NavKind.Steep => "Steep",
        NavKind.OpenGround => "Open ground",
        NavKind.SmallPieces => "Small pieces",
        _ => "Other",
    };

    /// <summary>What the kind rests on, for the legend.</summary>
    public static string Describe(long group) => (NavKind)group switch
    {
        NavKind.Water => "bit 19: at sea level",
        NavKind.WaterEdge => "bits 17, 18: mostly at sea level",
        NavKind.Road => "bit 13: on roads",
        NavKind.RoadBit8 => "bit 8: large pieces, half on roads",
        NavKind.BesideRoad => "bit 27: beside roads (pavement?)",
        NavKind.Steep => "bits 11, 15: steep slopes",
        NavKind.OpenGround => "bit 12: flat open ground",
        NavKind.SmallPieces => "bit 25: small pieces off roads (meaning unknown)",
        _ => "none of those bits",
    };

    /// <summary>The kind's colour, sRGB 0xRRGGBB.</summary>
    public static uint ColorOf(long group) => (NavKind)group switch
    {
        NavKind.Water => 0x3A7FDA,
        NavKind.WaterEdge => 0x7EC8E8,
        NavKind.Road => 0x5B6068,
        NavKind.RoadBit8 => 0x8A9099,
        NavKind.BesideRoad => 0xD2BE8C,
        NavKind.Steep => 0xD9653B,
        NavKind.OpenGround => 0x72B85C,
        NavKind.SmallPieces => 0x3F8F5A,
        _ => 0xA99CCB,
    };

    /// <summary>Every flag bit set, in words.</summary>
    public static string Bits(uint flags)
    {
        var bits = new List<string>();
        for (int b = 0; b < 32; b++)
        {
            if (Has(flags, b))
            {
                bits.Add(b.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        return bits.Count == 0 ? "none" : string.Join(", ", bits);
    }
}

/// <summary>Builds what the Model tab, the map and the exporters show of a navmesh tile.</summary>
public static class NavMeshModel
{
    /// <summary>The tile as a model with one mesh per polygon group, each in its colour, with a legend.</summary>
    /// <param name="hidden">Groups to leave out (the legend still lists them).</param>
    /// <param name="lift">Raises the surface this far (metres), so it shows above the ground it lies on.</param>
    public static ShownData Build(NavMesh tile, string name, IReadOnlySet<long>? hidden = null, float lift = 0)
    {
        var meshes = new Dictionary<long, ShapeMesh>();
        var sources = new Dictionary<long, List<SourceRef>>();
        var counts = new Dictionary<long, int>();
        var up = new Vector3(0, 0, lift);
        Span<Vector3> buffer = stackalloc Vector3[16];
        for (int p = 0; p < tile.Polygons.Length; p++)
        {
            NavPolygon polygon = tile.Polygons[p];
            if (polygon.Count < 3)
            {
                continue;
            }

            long group = NavFlags.GroupOf(polygon);
            counts[group] = counts.GetValueOrDefault(group) + 1;
            if (hidden?.Contains(group) == true)
            {
                continue;
            }

            if (!meshes.TryGetValue(group, out ShapeMesh? mesh))
            {
                meshes[group] = mesh = new ShapeMesh();
                sources[group] = [];
            }

            Span<Vector3> corners = buffer[..polygon.Count];
            for (int k = 0; k < polygon.Count; k++)
            {
                corners[k] = tile.Vertices[tile.Indices[polygon.FirstIndex + k]] + up;
            }

            int before = mesh.TriangleCount;
            mesh.Fan(corners, SurfaceNames.ToRgba(NavFlags.ColorOf(group)), p);
            for (int t = before; t < mesh.TriangleCount; t++)
            {
                sources[group].Add(new SourceRef(0, p));
            }
        }

        var modelMeshes = new List<ModelMesh>();
        var materials = new List<ModelMaterial>();
        var meshSources = new List<SourceRef[]>();
        foreach ((long group, ShapeMesh mesh) in meshes.OrderByDescending(m => counts[m.Key]))
        {
            if (mesh.ToMesh(NavFlags.NameOf(group), materials.Count, out _) is { } built)
            {
                materials.Add(new ModelMaterial(NavFlags.NameOf(group).Replace(' ', '_'), Color: CollisionModel.ColorVector(NavFlags.ColorOf(group))));
                modelMeshes.Add(built);
                meshSources.Add([.. sources[group]]);
            }
        }

        LegendRow[] legend = [.. counts.OrderByDescending(c => c.Value).Select(c => new LegendRow(c.Key, NavFlags.NameOf(c.Key), NavFlags.Describe(c.Key), NavFlags.ColorOf(c.Key), c.Value))];
        return new ShownData(new Model(name, modelMeshes, materials, [.. tile.Notes]), legend, [.. meshSources]);
    }
}

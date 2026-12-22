namespace Angel9.Formats.Physics;

public sealed partial class SurfaceNames
{
    /// <summary>
    /// Material names the readable part of the game's material list lacks: its first piece in
    /// common.rpf is not stored as a zlib stream, and it holds the base terrain materials. These
    /// names are as GTA6-Asset-Info (GPL, facts only) reports them; each was kept only because its
    /// id is one the game's collision uses (checked on the full install, 2026-11-27: together they
    /// name about a fifth of all collision polygons, see docs/format-notes.md → Collisions).
    /// </summary>
    public static IReadOnlyList<string> Reported { get; } =
    [
        "DEFAULT",
        "TERRAIN_CORAL",
        "TERRAIN_DIRT_COMPACT",
        "TERRAIN_DIRT_LOOSE",
        "TERRAIN_GRASS_DEAD",
        "TERRAIN_GRASS_LONG",
        "TERRAIN_GRASS_LUSH",
        "TERRAIN_GRASS_SHORT",
        "TERRAIN_GRAVEL_LARGE",
        "TERRAIN_GRAVEL_MEDIUM",
        "TERRAIN_GRAVEL_SMALL",
        "TERRAIN_GRAVEL_TRAP",
        "TERRAIN_LEAVES",
        "TERRAIN_LEAVES_DEAD",
        "TERRAIN_MIXED_DIRT_GRASS",
        "TERRAIN_MIXED_GRAVEL_DIRT",
        "TERRAIN_MIXED_GRAVEL_GRASS",
        "TERRAIN_MIXED_SAND_DIRT",
        "TERRAIN_MIXED_SAND_GRASS",
        "TERRAIN_MIXED_SAND_GRAVEL",
        "TERRAIN_MUD_HARD",
        "TERRAIN_MUD_SOFT",
        "TERRAIN_PINE_NEEDLES",
        "TERRAIN_ROCK_BRITTLE",
        "TERRAIN_SAND_COMPACT",
        "TERRAIN_SAND_LOOSE",
        "TERRAIN_SAND_SHELL",
        "TERRAIN_SAND_WET",
        "TERRAIN_SEAWEED",
        "TERRAIN_SOIL",
        "TERRAIN_TWIGS",
        "TERRAIN_WOODCHIPS",
    ];

    /// <summary>The reported names alone, for when the game's material list is not at hand.</summary>
    public static SurfaceNames Default { get; } = new(Reported);

    /// <summary>Names read from the game, then the reported ones for ids those leave unnamed.</summary>
    public static SurfaceNames FromGame(IEnumerable<string> harvested) => new(harvested.Concat(Reported));
}

using Angel9.Render.Scene;

namespace Angel9.Render.Rendering;

/// <summary>How a view draws. Immutable: the UI swaps in a new one.</summary>
/// <param name="Textured">Colour and normal maps (and vertex colours) on; plain grey otherwise.</param>
/// <param name="SmoothNormals">Shade with vertex normals (stored, or worked out); off shades each face flat.</param>
/// <param name="Grid">A ground grid under the scene.</param>
/// <param name="VSync">Wait for the display; off draws as fast as the GPU can (the benchmark).</param>
/// <param name="Samples">Multisampling: 1 or 4.</param>
/// <param name="MemoryBudget">GPU memory for meshes and textures; least recently drawn things are evicted beyond it.</param>
/// <param name="MaxTextureSize">Textures are uploaded from the largest level no bigger than this.</param>
/// <param name="Lighting">A light from the viewer (models), or sun and sky with haze (the world).</param>
/// <param name="FogDensity">Haze per metre with sun lighting; 0 for none.</param>
/// <param name="UploadMilliseconds">Time each frame may spend putting newly loaded meshes on the GPU (at least one goes up).</param>
/// <param name="MinPixels">Things whose bounds would look smaller than this many pixels across are not drawn; 0 draws everything.</param>
/// <param name="Hours">With sun lighting, the time of day (0 to 24) that sets the sun, sky and light (see <see cref="SkyModel"/>).</param>
/// <param name="LightGlows">With sun lighting, the scene's lights glow when it is dark and they are lit at that hour.</param>
/// <param name="LightMarkers">Marks where the scene's lights are, at any hour, in their colours.</param>
/// <param name="Shadows">With sun lighting, the sun casts shadows (three cascades to 600 m).</param>
/// <param name="LampLight">With sun lighting, lit lamps light the surfaces around them, as much as it is dark.</param>
/// <param name="Bloom">Bright parts (lamps, the sun on water) glow into their surroundings.</param>
/// <param name="GameSky">With sun lighting, the sky, sun and ambient in the colours of the game's timecycle; null for Angel9's own.</param>
public sealed record RenderSettings(
    bool Textured = true,
    bool Wireframe = false,
    bool SmoothNormals = true,
    bool Grid = false,
    bool VSync = true,
    int Samples = 4,
    LodPolicy? Lod = null,
    long MemoryBudget = 3L << 30,
    int MaxTextureSize = 4096,
    SceneLighting Lighting = SceneLighting.Headlight,
    float FogDensity = 0,
    double UploadMilliseconds = 3,
    float MinPixels = 0,
    float Hours = 13,
    bool LightGlows = true,
    bool LightMarkers = false,
    bool Shadows = false,
    bool LampLight = false,
    bool Bloom = false,
    GameSky? GameSky = null)
{
    public static RenderSettings Default { get; } = new();

    public LodPolicy LodPolicy => Lod ?? LodPolicy.Default;
}

/// <summary>How a scene is lit.</summary>
public enum SceneLighting
{
    /// <summary>From the viewer, as the software renderer does: every face the camera sees is lit.</summary>
    Headlight,

    /// <summary>The sun (or the moon) for the time of day, a sky behind, haze in the sky's colours, tone mapped.</summary>
    Sun,
}

/// <summary>What is under a pixel: an instance of the snapshot drawn, and how far away its surface is.</summary>
/// <param name="Instance">Index into <see cref="SceneSnapshot.Instances"/>.</param>
/// <param name="Distance">From the eye to the surface, in world units.</param>
/// <param name="Point">The surface point in world space.</param>
public sealed record PickResult(SceneSnapshot Snapshot, int Instance, float Distance, System.Numerics.Vector3 Point);

/// <summary>What the last frames cost and drew, for the readout.</summary>
/// <param name="FramesPerSecond">Frames presented per second over the last quarter second or so; 0 when the view only draws on change.</param>
/// <param name="CpuMilliseconds">Render-thread time per frame: culling, encoding, submitting (mean over the same window).</param>
/// <param name="DrawCalls">Draw calls in the last frame (one per mesh part per level drawn, any number of instances each).</param>
/// <param name="Instances">Instances drawn in the last frame.</param>
/// <param name="Triangles">Triangles drawn in the last frame, counting every instance.</param>
/// <param name="GpuBytes">Meshes and textures on the GPU.</param>
/// <param name="Loading">Archetypes and textures waiting or loading.</param>
/// <param name="Problems">Things that could not be shown (textures that could not be read, for one).</param>
/// <param name="LastProblem">The latest of those.</param>
public sealed record FrameStats(
    double FramesPerSecond,
    double CpuMilliseconds,
    int DrawCalls,
    int Instances,
    long Triangles,
    long GpuBytes,
    int Resident,
    int Loading,
    int Width,
    int Height,
    string Adapter,
    int Problems = 0,
    string? LastProblem = null)
{
    public static FrameStats Empty { get; } = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, string.Empty);

    /// <summary>Of the CPU time: culling, streaming bookkeeping and uploads before drawing.</summary>
    public double PrepareMilliseconds { get; init; }

    /// <summary>Of the CPU time: recording the draws.</summary>
    public double EncodeMilliseconds { get; init; }

    /// <summary>One line for the status bar, in the current culture's number format.</summary>
    public string Summary =>
        (FramesPerSecond > 0 ? $"{FramesPerSecond:N0} fps · " : "Drawn on change · ") + $"{CpuMilliseconds:0.00} ms CPU per frame"
        + $" · {DrawCalls:N0} draws · {Instances:N0} instances · {FormatCount(Triangles)} triangles · {GpuBytes / 1048576.0:N0} MiB"
        + (Loading > 0 ? $" · loading {Loading:N0}" : string.Empty)
        + (Problems > 0 ? $" · {Problems} not shown: {LastProblem}" : string.Empty);

    private static string FormatCount(long value) => value >= 1_000_000 ? $"{value / 1e6:0.0}M" : value >= 10_000 ? $"{value / 1e3:0}k" : $"{value:N0}";
}

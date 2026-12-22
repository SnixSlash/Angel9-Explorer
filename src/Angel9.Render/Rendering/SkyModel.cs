using System.Numerics;

namespace Angel9.Render.Rendering;

/// <summary>
/// The light of one moment of the day, in linear RGB on one scale (a white surface facing the
/// noon sun is about 3): where the sun and moon are, what the main light is, the sky's colours
/// and the ambient light from sky and ground, and the exposure that brings it to the screen.
/// </summary>
/// <param name="Hours">The time of day, 0 ≤ hours &lt; 24.</param>
/// <param name="SunDirection">Towards the sun, unit; Z below 0 when it is under the horizon.</param>
/// <param name="MoonDirection">Towards the moon, unit.</param>
/// <param name="LightDirection">Towards the main light: the sun by day, the moon by night.</param>
/// <param name="LightColor">That light's colour and strength, as it reaches the ground.</param>
/// <param name="Zenith">The sky straight up.</param>
/// <param name="Horizon">The sky at the horizon, away from the sun.</param>
/// <param name="Glow">Added towards the sun near the horizon (warm at dawn and dusk).</param>
/// <param name="AmbientUp">Light from the sky on a surface facing up.</param>
/// <param name="AmbientDown">Light from the ground on a surface facing down.</param>
/// <param name="Exposure">Scales the light before tone mapping.</param>
/// <param name="Night">0 by day, 1 by night (stars, the moon, lamps lit).</param>
public sealed record SkyLight(
    float Hours,
    Vector3 SunDirection,
    Vector3 MoonDirection,
    Vector3 LightDirection,
    Vector3 LightColor,
    Vector3 Zenith,
    Vector3 Horizon,
    Vector3 Glow,
    Vector3 AmbientUp,
    Vector3 AmbientDown,
    float Exposure,
    float Night);

/// <summary>
/// Angel9's own sky for a time of day: the sun's path for a latitude and season like the game's
/// setting (rising in the east, +X, highest in the south, −Y), sunlight reddened through the air
/// by its path length, and sky and ambient colours from a few keyframes by the sun's height.
/// These are chosen defaults, not the game's timecycle (see docs/format-notes.md).
/// </summary>
public static class SkyModel
{
    /// <summary>Degrees north (a latitude like the game's setting).</summary>
    public const float Latitude = 25.8f;

    /// <summary>
    /// The sun's declination in degrees: midsummer, so the sun rises at about 06:10 and sets at
    /// about 19:50, as the game's timecycle implies (its sun is off at 22:00 and 04:00 and at half
    /// strength at 05:00 and 20:00).
    /// </summary>
    public const float Declination = 23.44f;

    /// <summary>The hour the sun is highest (local clock time, an hour after solar noon as in summer time).</summary>
    public const float SolarNoon = 13;

    /// <summary>Strength of the sun overhead, on the scale of <see cref="SkyLight"/>.</summary>
    public const float SunStrength = 3.0f;

    // Thinning of sunlight per air mass (red, green, blue): blue is scattered most.
    private static readonly Vector3 Extinction = new(0.06f, 0.12f, 0.27f);
    private static readonly Vector3 SunTint = new(1.0f, 0.97f, 0.92f);
    private static readonly Vector3 MoonLight = new(0.06f, 0.08f, 0.14f);

    // At night, the city's own light scattered back from the air: a little warm light from all around.
    private static readonly Vector3 CityGlow = new(0.012f, 0.011f, 0.010f);
    internal static readonly Vector3 GroundAlbedo = new(0.30f, 0.28f, 0.25f);

    // Keyframes by the sine of the sun's height: zenith, horizon, glow.
    private static readonly (float Sine, Vector3 Zenith, Vector3 Horizon, Vector3 Glow)[] Keys =
    [
        (-1.00f, new(0.0040f, 0.0070f, 0.0180f), new(0.0110f, 0.0130f, 0.0230f), Vector3.Zero),
        (-0.30f, new(0.0045f, 0.0080f, 0.0200f), new(0.0120f, 0.0140f, 0.0250f), Vector3.Zero),
        (-0.10f, new(0.020f, 0.032f, 0.090f), new(0.10f, 0.08f, 0.12f), new(0.30f, 0.09f, 0.03f)),
        (0.00f, new(0.08f, 0.14f, 0.32f), new(0.50f, 0.38f, 0.32f), new(1.30f, 0.50f, 0.15f)),
        (0.15f, new(0.22f, 0.46f, 1.05f), new(1.05f, 1.05f, 1.02f), new(0.70f, 0.42f, 0.20f)),
        (0.45f, new(0.30f, 0.68f, 1.70f), new(1.35f, 1.60f, 1.95f), new(0.45f, 0.40f, 0.32f)),
        (1.00f, new(0.28f, 0.66f, 1.75f), new(1.30f, 1.58f, 1.95f), new(0.35f, 0.33f, 0.30f)),
    ];

    private const float DegreesToRadians = MathF.PI / 180;

    /// <summary>The light at <paramref name="hours"/> (taken modulo 24).</summary>
    public static SkyLight At(double hours)
    {
        float h = (float)(((hours % 24) + 24) % 24);
        Vector3 sun = SunDirection(h);
        Vector3 moon = -sun;
        float s = sun.Z;

        // Sunlight through the air: weaker and redder the lower the sun, gone once it has set.
        Vector3 transmitted = Transmittance(s) / Transmittance(1);
        Vector3 sunLight = SunTint * transmitted * SunStrength * SmoothStep(-0.015f, 0.035f, s);

        // The moon takes over as the sun goes down.
        float night = 1 - SmoothStep(-0.16f, 0.02f, s);
        Vector3 moonLight = MoonLight * SmoothStep(0.0f, 0.25f, moon.Z) * night;
        bool sunLeads = sunLight.X >= moonLight.X;
        Vector3 lightDirection = sunLeads ? sun : moon;
        Vector3 lightColor = sunLeads ? sunLight : moonLight;

        (Vector3 zenith, Vector3 horizon, Vector3 glow) = Sky(s);
        Vector3 ambientUp = (((zenith * 0.6f) + (horizon * 0.4f)) * 0.42f) + (CityGlow * night);
        Vector3 ambientDown = GroundAlbedo * ((lightColor * MathF.Max(lightDirection.Z, 0)) + ambientUp) * 0.35f;

        // Exposure from how bright the scene is, so night is darker than day but still readable.
        float key = (Luminance(lightColor) * MathF.Max(lightDirection.Z, 0.2f)) + (Luminance(ambientUp) * 2) + (Luminance(horizon) * 0.5f);
        float exposure = Math.Clamp(0.85f / MathF.Max(key, 1e-4f), 0.2f, 2.2f);
        return new SkyLight(h, sun, moon, lightDirection, lightColor, zenith, horizon, glow, ambientUp, ambientDown, exposure, night);
    }

    /// <summary>Towards the sun at <paramref name="hours"/>: east +X, north +Y, up +Z.</summary>
    public static Vector3 SunDirection(float hours)
    {
        float hourAngle = (hours - SolarNoon) * 15 * DegreesToRadians;
        float latitude = Latitude * DegreesToRadians, declination = Declination * DegreesToRadians;
        float east = -MathF.Cos(declination) * MathF.Sin(hourAngle);
        float north = (MathF.Cos(latitude) * MathF.Sin(declination)) - (MathF.Sin(latitude) * MathF.Cos(declination) * MathF.Cos(hourAngle));
        float up = (MathF.Sin(latitude) * MathF.Sin(declination)) + (MathF.Cos(latitude) * MathF.Cos(declination) * MathF.Cos(hourAngle));
        return Vector3.Normalize(new Vector3(east, north, up));
    }

    private static Vector3 Transmittance(float sine)
    {
        // Kasten and Young's air mass for the sun's height in degrees.
        float elevation = MathF.Asin(Math.Clamp(sine, -1, 1)) / DegreesToRadians;
        float mass = elevation <= -0.5f ? 40 : MathF.Min(40, 1 / (MathF.Max(sine, 0) + (0.50572f * MathF.Pow(MathF.Max(elevation + 6.07995f, 0.01f), -1.6364f))));
        return new Vector3(MathF.Exp(-Extinction.X * mass), MathF.Exp(-Extinction.Y * mass), MathF.Exp(-Extinction.Z * mass));
    }

    private static (Vector3 Zenith, Vector3 Horizon, Vector3 Glow) Sky(float sine)
    {
        for (int k = 1; k < Keys.Length; k++)
        {
            if (sine <= Keys[k].Sine)
            {
                (float s0, Vector3 z0, Vector3 h0, Vector3 g0) = Keys[k - 1];
                (float s1, Vector3 z1, Vector3 h1, Vector3 g1) = Keys[k];
                float t = SmoothStep(s0, s1, sine);
                return (Vector3.Lerp(z0, z1, t), Vector3.Lerp(h0, h1, t), Vector3.Lerp(g0, g1, t));
            }
        }

        return (Keys[^1].Zenith, Keys[^1].Horizon, Keys[^1].Glow);
    }

    private static float Luminance(Vector3 c) => (0.2126f * c.X) + (0.7152f * c.Y) + (0.0722f * c.Z);

    private static float SmoothStep(float edge0, float edge1, float x)
    {
        float t = Math.Clamp((x - edge0) / (edge1 - edge0), 0, 1);
        return t * t * (3 - (2 * t));
    }
}

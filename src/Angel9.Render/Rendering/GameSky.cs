using System.Numerics;
using Angel9.Formats.World;

namespace Angel9.Render.Rendering;

/// <summary>
/// The sky in the game's own colours, from its timecycle. The game draws a physically based
/// atmosphere (planet and air-layer sizes, Rayleigh, Mie and ozone constants in the timecycle)
/// and tints the result per hour; it keeps no sky colours to read. So this works the colours out
/// the same way: single scattering of sunlight (or moonlight) through that atmosphere for the
/// zenith, the horizon and the glow towards the sun, the sunlight's colour after its path through
/// the air, and the sky's light on an upward surface for the ambient; then the timecycle's tints
/// for the hour. How bright each is stays on Angel9's scale (<see cref="SkyModel"/>): the game's
/// exposure range and light units are not known, so only the colours are the game's. The sun's
/// path is Angel9's too (the timecycle has none).
/// </summary>
public sealed class GameSky(Timecycle cycle)
{
    // Absolute scales per kilometre: the standard Earth values (Hillaire 2020) for the timecycle's
    // colours, which are those values up to one factor per term.
    private const float RayleighScale = 33.1e-3f / 0.9131f;
    private const float MieScale = 3.996e-3f / 0.5767f;
    private const float MieAbsorptionScale = 0.444e-3f / 0.5767f;
    private const float OzoneScale = 1.881e-3f / 0.9434f;

    // The viewer's height above sea level, in kilometres.
    private const float ViewHeight = 0.1f;

    private const int ViewSteps = 24;
    private const int LightSteps = 12;

    public Timecycle Cycle => cycle;

    /// <summary>The light at <paramref name="hours"/>: Angel9's brightness in the game's colours.</summary>
    public SkyLight At(double hours)
    {
        SkyLight model = SkyModel.At(hours);
        float h = model.Hours;
        Atmosphere air = Atmosphere.Of(cycle, h);
        Vector3 sun = model.SunDirection, moon = model.MoonDirection;
        Vector3 sunTint = cycle.Color("sky_scattering_sun_col", h) * cycle.Value("sky_scattering_sun_intensity_multiplier", h, 1);
        Vector3 moonTint = cycle.Color("sky_scattering_moon_col", h) * cycle.Color("sky_moon_col", h) * cycle.Value("sky_scattering_moon_intensity_multiplier", h, 0.3f) * MoonToSun;
        Vector3 skyTint = cycle.Color("sky_scattering_sky_col", h);
        float multiple = cycle.Value("sky_new_intensity_multiscattering", h, 1) * (1 + cycle.Value("sky_new_multiscattering_extra_boost", h, 0.3f));

        // Each direction is traced once: single scattering of sunlight and moonlight, and how much
        // light from all around it scatters (for the higher orders, below).
        Vector3 flatSun = Vector3.Normalize(new Vector3(sun.X, sun.Y, 0) + new Vector3(1e-4f, 0, 0));
        float low = MathF.Sin(4 * MathF.PI / 180), across = MathF.Cos(4 * MathF.PI / 180);
        float high = MathF.Sin(75 * MathF.PI / 180), over = MathF.Cos(75 * MathF.PI / 180);
        var directions = new List<(Vector3 Direction, float Weight)>
        {
            // The upper sky away from the sun (straight up is in the sun's halo at midday; the shader adds the halo),
            // the horizon away from the sun and towards it.
            (new Vector3(-flatSun.X * over, -flatSun.Y * over, high), 0),
            (new Vector3(-flatSun.X * across, -flatSun.Y * across, low), 0),
            (new Vector3(flatSun.X * across, flatSun.Y * across, low), 0),
        };

        // The sky dome for the light on an upward surface: bands of equal height, eight ways round.
        const float Band = MathF.PI / 2 / Bands;
        for (int b = 0; b < Bands; b++)
        {
            float elevation = (b + 0.5f) * Band, z = MathF.Sin(elevation), flat = MathF.Cos(elevation);
            for (int a = 0; a < Azimuths; a++)
            {
                float azimuth = (a + 0.5f) * MathF.Tau / Azimuths;
                directions.Add((new Vector3(MathF.Cos(azimuth) * flat, MathF.Sin(azimuth) * flat, z), z * flat * Band * MathF.Tau / Azimuths));
            }
        }

        var single = new Vector3[directions.Count];
        var spread = new Vector3[directions.Count];
        Vector3 firstIrradiance = Vector3.Zero;
        for (int i = 0; i < directions.Count; i++)
        {
            (Vector3 bySun, Vector3 byMoon, Vector3 scattered) = air.Trace(directions[i].Direction, sun, moon);
            single[i] = (bySun * sunTint) + (byMoon * moonTint);
            spread[i] = scattered;
            firstIrradiance += single[i] * directions[i].Weight;
        }

        // The higher orders, roughly: the sky's average light (the ground taken as dark) scattered
        // once more, boosted as the timecycle's multiple-scattering settings say.
        Vector3 fill = firstIrradiance / MathF.Tau * multiple;
        Vector3 Sky(int i) => skyTint * (single[i] + (spread[i] * fill));
        Vector3 zenith = Sky(0), away = Sky(1), toward = Sky(2);

        // One factor for the whole sky keeps the game's zenith-to-horizon balance.
        float skyScale = Scale(model.Zenith + model.Horizon, zenith + away);
        Vector3 glow = Vector3.Max(toward - away, Vector3.Zero) * skyScale;
        float glowCap = (Luminance(model.Horizon) * 2) + Luminance(model.Glow);
        if (Luminance(glow) > glowCap)
        {
            glow *= glowCap / Luminance(glow);
        }

        // The main light: sunlight through the air (or moonlight), tinted by the hour.
        bool sunLeads = Vector3.Dot(model.LightDirection, sun) > 0;
        Vector3 lightTint = cycle.Color("light_dir_col", h);
        Vector3 light = sunLeads
            ? air.Transmittance(ViewHeight, sun.Z) * cycle.Color("sky_scattering_sun_col", h) * lightTint
            : air.Transmittance(ViewHeight, moon.Z) * cycle.Color("sky_moon_col", h) * lightTint;
        light = Recolor(model.LightColor, light);

        // The sky's light on an upward surface, from the same sky.
        Vector3 irradiance = Vector3.Zero;
        for (int i = 3; i < directions.Count; i++)
        {
            irradiance += Sky(i) * directions[i].Weight;
        }

        irradiance *= cycle.Color("ambient_sky_color_mult", h);
        Vector3 ambientUp = Recolor(model.AmbientUp, irradiance);
        Vector3 ambientDown = SkyModel.GroundAlbedo * ((light * MathF.Max(model.LightDirection.Z, 0)) + ambientUp) * 0.35f;
        return model with
        {
            LightColor = light,
            Zenith = zenith * skyScale,
            Horizon = away * skyScale,
            Glow = glow,
            AmbientUp = ambientUp,
            AmbientDown = ambientDown,
        };
    }

    /// <summary>Moonlight against sunlight: the game's illuminances (about 1 lux and 100,000).</summary>
    private const float MoonToSun = 1e-5f;

    private const int Azimuths = 8;

    private const int Bands = 5;

    /// <summary><paramref name="color"/>'s hue at <paramref name="brightness"/>'s luminance; the latter as it is where the former is black.</summary>
    private static Vector3 Recolor(Vector3 brightness, Vector3 color)
    {
        float l = Luminance(color);
        return l > 1e-12f ? color * (Luminance(brightness) / l) : brightness;
    }

    private static float Scale(Vector3 target, Vector3 value)
    {
        float l = Luminance(value);
        return l > 1e-12f ? Luminance(target) / l : 0;
    }

    private static float Luminance(Vector3 c) => (0.2126f * c.X) + (0.7152f * c.Y) + (0.0722f * c.Z);

    /// <summary>The air's make-up for an hour, in kilometres, with single scattering through it.</summary>
    private readonly record struct Atmosphere(
        float Ground, float Top, Vector3 Rayleigh, float RayleighHeight, Vector3 MieScattering, Vector3 MieExtinction, float MieHeight,
        Vector3 Ozone, float OzoneWidth, Vector2 OzoneLow, Vector2 OzoneHigh, float G)
    {
        public static Atmosphere Of(Timecycle cycle, float h)
        {
            float ground = cycle.Value("sky_new_planet_radius", h, 6360);
            Vector3 mie = cycle.Color("sky_new_mie_scattering_col", h, 0.5767f) * cycle.Value("sky_new_mie_scattering_intensity", h, 1) * MieScale;
            Vector3 absorb = cycle.Color("sky_new_mie_absorption_col", h, 0.5767f) * cycle.Value("sky_new_mie_absorption_intensity", h, 1) * MieAbsorptionScale;
            return new Atmosphere(
                ground,
                ground + cycle.Value("sky_new_karman_line", h, 100),
                Color(cycle, "sky_new_ray_scattering_col", h, new Vector3(0.1598f, 0.3738f, 0.9131f)) * cycle.Value("sky_new_ray_scattering_intensity", h, 1) * RayleighScale,
                cycle.Value("sky_new_ray_density_scale", h, 8),
                mie,
                mie + absorb,
                cycle.Value("sky_new_mie_density_scale", h, 1.2f),
                Color(cycle, "sky_new_ozo_extinction_col", h, new Vector3(0.3262f, 0.9434f, 0.0427f)) * cycle.Value("sky_new_ozo_extinction_intensity", h, 1) * OzoneScale,
                cycle.Value("sky_new_ozo_0_width", h, 25),
                new Vector2(cycle.Value("sky_new_ozo_0_linear", h, 1 / 15f), cycle.Value("sky_new_ozo_0_constant", h, -2 / 3f)),
                new Vector2(cycle.Value("sky_new_ozo_1_linear", h, -1 / 15f), cycle.Value("sky_new_ozo_1_constant", h, 8 / 3f)),
                Math.Clamp(cycle.Value("sky_new_mie_phase_eccentricity", h, 0.8f), -0.95f, 0.95f));
        }

        /// <summary>A colour from three variables, each falling back to the full game's value.</summary>
        private static Vector3 Color(Timecycle cycle, string prefix, float h, Vector3 otherwise) =>
            new(cycle.Value(prefix + "_r", h, otherwise.X), cycle.Value(prefix + "_g", h, otherwise.Y), cycle.Value(prefix + "_b", h, otherwise.Z));

        /// <summary>Light along a ray from a height (km) at an angle (its sine) to the top of the air; none if the ground is in the way.</summary>
        public Vector3 Transmittance(float height, float sine)
        {
            var from = new Vector3(0, 0, Ground + height);
            var direction = new Vector3(MathF.Sqrt(MathF.Max(0, 1 - (sine * sine))), 0, sine);
            return Transmittance(from, direction);
        }

        /// <summary>
        /// Along a view ray, per unit of light from above the air: the sunlight and the moonlight
        /// scattered towards the viewer, and the share of light coming from all around that would be
        /// (the scattering coefficient summed along the ray, thinned by the air in between).
        /// </summary>
        public (Vector3 Sun, Vector3 Moon, Vector3 Scattered) Trace(Vector3 view, Vector3 sun, Vector3 moon)
        {
            var eye = new Vector3(0, 0, Ground + ViewHeight);
            float length = RayLength(eye, view);
            if (length <= 0)
            {
                return default;
            }

            (float sunRayleigh, float sunMie) = Phases(Vector3.Dot(view, sun));
            (float moonRayleigh, float moonMie) = Phases(Vector3.Dot(view, moon));
            float step = length / ViewSteps;
            Vector3 bySun = Vector3.Zero, byMoon = Vector3.Zero, scattered = Vector3.Zero, depth = Vector3.Zero;
            for (int i = 0; i < ViewSteps; i++)
            {
                Vector3 at = eye + (view * ((i + 0.5f) * step));
                (float r, float m, float o) = Densities(at.Length() - Ground);
                depth += Extinction(r, m, o) * step;
                Vector3 seen = Exp(-depth) * step;
                scattered += seen * ((Rayleigh * r) + (MieScattering * m));
                if (Transmittance(at, sun) is var toSun && toSun != Vector3.Zero)
                {
                    bySun += seen * toSun * ((Rayleigh * (r * sunRayleigh)) + (MieScattering * (m * sunMie)));
                }

                if (Transmittance(at, moon) is var toMoon && toMoon != Vector3.Zero)
                {
                    byMoon += seen * toMoon * ((Rayleigh * (r * moonRayleigh)) + (MieScattering * (m * moonMie)));
                }
            }

            return (bySun, byMoon, scattered);
        }

        /// <summary>The Rayleigh and Mie (Cornette–Shanks) phase functions at the cosine between view and light.</summary>
        private (float Rayleigh, float Mie) Phases(float mu)
        {
            float g2 = G * G;
            return (3 / (16 * MathF.PI) * (1 + (mu * mu)),
                3 / (8 * MathF.PI) * (1 - g2) * (1 + (mu * mu)) / ((2 + g2) * MathF.Pow(MathF.Max(1 + g2 - (2 * G * mu), 1e-4f), 1.5f)));
        }

        private Vector3 Transmittance(Vector3 from, Vector3 direction)
        {
            if (HitsGround(from, direction))
            {
                return Vector3.Zero;
            }

            float length = RayLength(from, direction);
            float step = length / LightSteps;
            Vector3 depth = Vector3.Zero;
            for (int i = 0; i < LightSteps; i++)
            {
                (float r, float m, float o) = Densities((from + (direction * ((i + 0.5f) * step))).Length() - Ground);
                depth += Extinction(r, m, o) * step;
            }

            return Exp(-depth);
        }

        private (float Rayleigh, float Mie, float Ozone) Densities(float height)
        {
            height = MathF.Max(height, 0);
            float ozone = height < OzoneWidth ? (OzoneLow.X * height) + OzoneLow.Y : (OzoneHigh.X * height) + OzoneHigh.Y;
            return (MathF.Exp(-height / RayleighHeight), MathF.Exp(-height / MieHeight), Math.Clamp(ozone, 0, 1));
        }

        private Vector3 Extinction(float r, float m, float o) => (Rayleigh * r) + (MieExtinction * m) + (Ozone * o);

        private bool HitsGround(Vector3 from, Vector3 direction)
        {
            float b = Vector3.Dot(from, direction);
            float c = from.LengthSquared() - (Ground * Ground);
            return b < 0 && (b * b) - c >= 0;
        }

        /// <summary>From a point inside the air to where a ray leaves it (or meets the ground).</summary>
        private float RayLength(Vector3 from, Vector3 direction)
        {
            float b = Vector3.Dot(from, direction);
            float c = from.LengthSquared() - (Top * Top);
            float far = -b + MathF.Sqrt(MathF.Max(0, (b * b) - c));
            float cg = from.LengthSquared() - (Ground * Ground);
            float dg = (b * b) - cg;
            if (b < 0 && dg >= 0)
            {
                far = MathF.Min(far, -b - MathF.Sqrt(dg));
            }

            return far;
        }

        private static Vector3 Exp(Vector3 v) => new(MathF.Exp(v.X), MathF.Exp(v.Y), MathF.Exp(v.Z));
    }
}

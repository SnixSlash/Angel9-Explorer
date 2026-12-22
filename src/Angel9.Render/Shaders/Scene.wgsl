// Angel9 scene shaders: instanced meshes (opaque, cut-out, blended, decals), the sky, wireframe
// edges, the ground grid, and an ID pass for picking.
// Positions are in the game's Z-up world. Depth is reversed (1 near, 0 far), compare "greater".
// Lighting is worked out in linear light: colour maps are read through sRGB views (or turned
// linear here), material and vertex colours are sRGB, and the result is encoded back to sRGB
// for the (UNORM) target. With the sun, light is on a scale where a white surface facing the
// noon sun is about 3; it is exposed and tone mapped per fragment before encoding.

struct Frame {
    view_proj: mat4x4<f32>,
    // From clip space back to the world (the sky's view rays).
    inverse_view_proj: mat4x4<f32>,
    eye: vec4<f32>,
    // x: textures on, y: smooth normals on, z: wire depth pull (fraction), w: encode output as sRGB
    options: vec4<f32>,
    wire_color: vec4<f32>,
    // x: plane height, y: line spacing, z: half extent, w: opacity
    grid: vec4<f32>,
    // xy: centre of the grid
    grid_center: vec4<f32>,
    // xyz: direction towards the main light, the sun or the moon (unit), w: 0 headlight (lit from the viewer), 1 sun and sky
    sun: vec4<f32>,
    // rgb: the sky at the zenith (linear), w: fog density per metre
    sky: vec4<f32>,
    // x: instance to highlight + 1 (0 for none), yzw: highlight colour (linear)
    highlight: vec4<f32>,
    // rgb: the main light's colour and strength, w: exposure
    light: vec4<f32>,
    // rgb: the sky at the horizon, w: night (0 day … 1 night)
    horizon: vec4<f32>,
    // rgb: glow towards the sun near the horizon, w: unused
    glow: vec4<f32>,
    // rgb: ambient light from above (sky) and below (ground)
    ambient_up: vec4<f32>,
    ambient_down: vec4<f32>,
    // xyz: towards the sun, even under the horizon (the sky's sun disc); w: unused
    sun_sky: vec4<f32>,
    // xyz: towards the moon; w: unused
    moon: vec4<f32>,
    // x: the hour (0 to 23), y: how strongly lights glow (0 by day), z: pixels per metre at 1 m, w: seconds (waves)
    lamps: vec4<f32>,
    // The camera's right and up directions, for sprites that face it.
    camera_right: vec4<f32>,
    camera_up: vec4<f32>,
    // The lamp grid: xy south-west corner, z cell size, w cells per side (0: no lamps)
    lamp_grid: vec4<f32>,
};

// A 3×4 affine transform as rows (world = row · (p, 1)), plus a tint.
struct Instance {
    row0: vec4<f32>,
    row1: vec4<f32>,
    row2: vec4<f32>,
    tint: vec4<f32>,
};

struct Material {
    color: vec4<f32>,
    // x: diffuse present, y: normal map present, z: diffuse channels, w: normal channels
    // (channels: 0 RGBA, 1 red only, 2 red and green; +4 if signed; +8 if sRGB to be decoded here)
    flags: vec4<u32>,
    // x: part has texture coordinates, y: part uses vertex colours, z: alpha (0 opaque, 1 cut-out, 2 blend, 3 decal)
    part: vec4<u32>,
    // x: diffuse texture slot, y: normal map slot (texture binding arrays only)
    slots: vec4<u32>,
};

@group(0) @binding(0) var<uniform> frame: Frame;
@group(0) @binding(1) var<storage, read> instances: array<Instance>;

// The bindings that differ between one bind group per material and one texture binding array
// for all, with the functions the rest uses to reach them (visible instances, materials,
// textures), are put in here when the shader is loaded:
//#BINDINGS

// Lamps that light surfaces at night: a grid of cells around the camera, each listing the lamps
// that reach it (frame.lamp_grid: xy the grid's south-west corner, z the cell size, w cells per side).
struct Lamp {
    position: vec3<f32>,
    radius: f32,
    color: u32,
    hours: u32,
    intensity: f32,
    cone_cos: f32,
    direction: vec3<f32>,
    reserved: f32,
};

@group(0) @binding(3) var<storage, read> lamps: array<Lamp>;
@group(0) @binding(4) var<storage, read> lamp_cells: array<vec2<u32>>;
@group(0) @binding(5) var<storage, read> lamp_index: array<u32>;

// The light the lamps of a point's cell give a surface facing n.
fn lamp_light(world: vec3<f32>, n: vec3<f32>) -> vec3<f32> {
    let grid = frame.lamp_grid;
    if (grid.w < 0.5 || frame.lamps.y <= 0.001) {
        return vec3<f32>(0.0);
    }
    let cell = vec2<i32>(floor((world.xy - grid.xy) / grid.z));
    let side = i32(grid.w);
    if (cell.x < 0 || cell.y < 0 || cell.x >= side || cell.y >= side) {
        return vec3<f32>(0.0);
    }
    let entry = lamp_cells[u32(cell.y * side + cell.x)];
    var sum = vec3<f32>(0.0);
    for (var k = 0u; k < entry.y; k++) {
        let lamp = lamps[lamp_index[entry.x + k]];
        let to_lamp = lamp.position - world;
        let d2 = dot(to_lamp, to_lamp);
        let r2 = lamp.radius * lamp.radius;
        if (d2 >= r2) {
            continue;
        }
        let d = sqrt(max(d2, 1e-6));
        let l = to_lamp / d;
        let falloff = 1.0 - d2 / r2;
        var amount = falloff * falloff / (1.0 + d2 * 0.04) * max(dot(n, l), 0.0);
        if (lamp.cone_cos > -0.99) {
            amount *= smoothstep(lamp.cone_cos, min(lamp.cone_cos + 0.15, 1.0), dot(-l, lamp.direction));
        }
        sum += srgb_to_linear(unpack4x8unorm(lamp.color).rgb) * lamp.intensity * amount;
    }
    return sum * frame.lamps.y;
}

// Sun shadows: three cascades of a depth map seen from the sun, each covering a band of distance
// from the camera (group 2 of the main passes; the shadow passes use binding 3 instead).
struct Shadow {
    view_proj: array<mat4x4<f32>, 3>,
    // xyz: where each cascade ends (metres from the eye), w: where shadows start fading out
    ends: vec4<f32>,
    // xyz: one shadow texel in metres per cascade, w: 1 when shadows are on
    texels: vec4<f32>,
    // x: depth bias, y: texel size in UV, zw: unused
    params: vec4<f32>,
};

@group(2) @binding(0) var shadow_map: texture_depth_2d_array;
@group(2) @binding(1) var shadow_sampler: sampler_comparison;
@group(2) @binding(2) var<uniform> shadow: Shadow;

// How much of the sun reaches a point: 1 lit, 0 in shadow, soft over a few texels.
fn shadow_at(world: vec3<f32>, n: vec3<f32>, distance: f32) -> f32 {
    if (shadow.texels.w < 0.5 || distance > shadow.ends.z) {
        return 1.0;
    }
    var c = 0;
    if (distance > shadow.ends.x) {
        c = 1;
    }
    if (distance > shadow.ends.y) {
        c = 2;
    }
    // Pushed out along the normal by a texel or two, so a surface does not shadow itself.
    let p = shadow.view_proj[c] * vec4<f32>(world + n * shadow.texels[c] * 1.5, 1.0);
    let uv = vec2<f32>(p.x * 0.5 + 0.5, 0.5 - p.y * 0.5);
    if (any(uv < vec2<f32>(0.0)) || any(uv > vec2<f32>(1.0)) || p.z > 1.0) {
        return 1.0;
    }
    let depth = p.z - shadow.params.x;
    let d = shadow.params.y;
    var lit = 0.0;
    lit += textureSampleCompareLevel(shadow_map, shadow_sampler, uv + vec2<f32>(-d, -d), c, depth);
    lit += textureSampleCompareLevel(shadow_map, shadow_sampler, uv + vec2<f32>(d, -d), c, depth);
    lit += textureSampleCompareLevel(shadow_map, shadow_sampler, uv + vec2<f32>(-d, d), c, depth);
    lit += textureSampleCompareLevel(shadow_map, shadow_sampler, uv + vec2<f32>(d, d), c, depth);
    let fade = smoothstep(shadow.ends.w, shadow.ends.z, distance);
    return mix(lit * 0.25, 1.0, fade);
}

struct VertexIn {
    @location(0) position: vec3<f32>,
    @location(1) normal: vec3<f32>,
    @location(2) uv: vec2<f32>,
    @location(3) color: vec4<f32>,
    @builtin(instance_index) instance: u32,
};

struct VertexOut {
    @builtin(position) clip: vec4<f32>,
    @location(0) world: vec3<f32>,
    @location(1) normal: vec3<f32>,
    @location(2) uv: vec2<f32>,
    @location(3) color: vec4<f32>,
    @location(4) @interpolate(flat) id: u32,
    @location(5) tint: vec4<f32>,
    @location(6) @interpolate(flat) material: u32,
};

fn transform_point(inst: Instance, p: vec3<f32>) -> vec3<f32> {
    let h = vec4<f32>(p, 1.0);
    return vec3<f32>(dot(inst.row0, h), dot(inst.row1, h), dot(inst.row2, h));
}

fn transform_dir(inst: Instance, d: vec3<f32>) -> vec3<f32> {
    return vec3<f32>(dot(inst.row0.xyz, d), dot(inst.row1.xyz, d), dot(inst.row2.xyz, d));
}

fn srgb_to_linear(c: vec3<f32>) -> vec3<f32> {
    let low = c / 12.92;
    let high = pow((c + vec3<f32>(0.055)) / 1.055, vec3<f32>(2.4));
    return select(high, low, c <= vec3<f32>(0.04045));
}

fn linear_to_srgb(c: vec3<f32>) -> vec3<f32> {
    let x = clamp(c, vec3<f32>(0.0), vec3<f32>(1.0));
    let low = x * 12.92;
    let high = 1.055 * pow(x, vec3<f32>(1.0 / 2.4)) - vec3<f32>(0.055);
    return select(high, low, x <= vec3<f32>(0.0031308));
}

fn sun_lit() -> bool {
    return frame.sun.w > 0.5;
}

// The sky's light along a direction (no sun disc, moon or stars): a gradient from the horizon
// up to the zenith, a glow towards the sun that is strongest low down, and haze below the horizon.
fn sky_color(dir: vec3<f32>) -> vec3<f32> {
    let up = max(dir.z, 0.0);
    var c = mix(frame.horizon.rgb, frame.sky.rgb, pow(up, 0.5));
    let sun = frame.sun_sky.xyz;
    let flat_length = length(dir.xy) * length(sun.xy);
    var toward = 0.0;
    if (flat_length > 1e-5) {
        toward = dot(dir.xy, sun.xy) / flat_length * 0.5 + 0.5;
    }
    let low = exp(-up * 5.0);
    let near_sun = max(dot(dir, sun), 0.0);
    c += frame.glow.rgb * (low * toward * toward * toward + pow(near_sun, 12.0) * 0.5);
    if (dir.z < 0.0) {
        // Under the horizon: the haze darkens towards the ground.
        c = mix(c, frame.horizon.rgb * 0.55 + frame.ambient_down.rgb * 0.3, smoothstep(0.0, 0.35, -dir.z));
    }
    return c;
}

fn hash3(p: vec3<f32>) -> f32 {
    let q = fract(p * vec3<f32>(0.1031, 0.1030, 0.0973));
    let r = q + dot(q, q.yzx + vec3<f32>(33.33));
    return fract((r.x + r.y) * r.z);
}

// The sky behind everything: the gradient, the sun's disc and halo, and at night stars and the moon.
fn sky_full(dir: vec3<f32>) -> vec3<f32> {
    var c = sky_color(dir);
    let sun = frame.sun_sky.xyz;
    let mu = dot(dir, sun);
    let above = smoothstep(-0.02, 0.01, dir.z);
    // The disc (about half a degree across, softened) and a halo around it, both fading as the sun sets.
    let disc = smoothstep(0.99996, 0.99999, mu);
    let sun_up = smoothstep(-0.03, 0.02, sun.z);
    c += (vec3<f32>(60.0, 55.0, 45.0) * disc + frame.glow.rgb * pow(max(mu, 0.0), 400.0) * 3.0) * sun_up * above;
    let night = frame.horizon.w;
    if (night > 0.0 && dir.z > 0.0) {
        // Stars: one in some cells of a fine grid of directions, twinkle-free.
        let cell = floor(dir * 420.0);
        let h = hash3(cell);
        let star = step(0.9965, h) * (h - 0.9965) / 0.0035;
        c += vec3<f32>(0.9, 0.95, 1.0) * star * star * 0.35 * night * smoothstep(0.0, 0.15, dir.z);
        // The moon: a pale disc, a little bigger than the sun.
        let m = dot(dir, frame.moon.xyz);
        c += vec3<f32>(0.55, 0.58, 0.62) * smoothstep(0.99985, 0.99990, m) * night + vec3<f32>(0.02, 0.025, 0.04) * pow(max(m, 0.0), 60.0) * night;
    }
    return c;
}

// Narkowicz's fit of the ACES filmic curve: highlights roll off instead of clipping.
fn tone_map(c: vec3<f32>) -> vec3<f32> {
    let x = max(c, vec3<f32>(0.0));
    return clamp((x * (2.51 * x + vec3<f32>(0.03))) / (x * (2.43 * x + vec3<f32>(0.59)) + vec3<f32>(0.14)), vec3<f32>(0.0), vec3<f32>(1.0));
}

@vertex
fn vs_mesh(v: VertexIn) -> VertexOut {
    let index = instance_of(v.instance);
    let inst = instances[index];
    let world = transform_point(inst, v.position);
    var out: VertexOut;
    out.material = material_of(v.instance);
    out.clip = frame.view_proj * vec4<f32>(world, 1.0);
    out.world = world;
    out.normal = transform_dir(inst, v.normal);
    out.uv = v.uv;
    out.color = v.color * inst.tint;
    out.id = index;
    out.tint = inst.tint;
    return out;
}

fn read_channels(texel: vec4<f32>, channels: u32) -> vec4<f32> {
    var t = texel;
    if ((channels & 4u) != 0u) {
        t = t * 0.5 + vec4<f32>(0.5);
    }
    let kind = channels & 3u;
    if (kind == 1u) {
        t = vec4<f32>(t.rrr, 1.0);
    }
    if ((channels & 8u) != 0u) {
        t = vec4<f32>(srgb_to_linear(t.rgb), t.a);
    }
    return t;
}

fn tangent_normal(texel: vec4<f32>, channels: u32) -> vec3<f32> {
    // Signed formats already read −1…1; unsigned ones are 0…1.
    var xy = texel.xy;
    var z = texel.z;
    if ((channels & 4u) == 0u) {
        xy = xy * 2.0 - vec2<f32>(1.0);
        z = z * 2.0 - 1.0;
    }
    if ((channels & 3u) == 2u) {
        z = sqrt(max(0.0, 1.0 - dot(xy, xy)));
    }
    return vec3<f32>(xy, z);
}

// A lit fragment in linear light, and the colour map's alpha.
struct Shaded {
    color: vec3<f32>,
    alpha: f32,
    highlighted: bool,
};

fn shade(in: VertexOut) -> Shaded {
    // Derivatives and samples first, while control flow is still uniform.
    let dp1 = dpdx(in.world);
    let dp2 = dpdy(in.world);
    let duv1 = dpdx(in.uv);
    let duv2 = dpdy(in.uv);
    let diffuse_texel = sample_diffuse(in.material, in.uv);
    let normal_texel = sample_normal(in.material, in.uv);
    let material = material_at(in.material);

    let to_eye_raw = frame.eye.xyz - in.world;
    let distance = length(to_eye_raw);
    let to_eye = to_eye_raw / max(distance, 1e-6);
    var face = cross(dp1, dp2);
    face = select(to_eye, normalize(face), dot(face, face) > 1e-30);
    var n = face;
    if (frame.options.y > 0.5 && dot(in.normal, in.normal) > 1e-12) {
        n = normalize(in.normal);
    }
    // Two-sided: models' winding is not always consistent, and leaves are seen from both sides.
    if (dot(n, to_eye) < 0.0) {
        n = -n;
    }

    let textured = frame.options.x > 0.5;
    let has_uv = material.part.x != 0u;
    if (textured && has_uv && material.flags.y != 0u) {
        // Tangent frame from screen-space derivatives (no stored tangents needed):
        // tangent along u, bitangent along v (v points down, DirectX-style normal maps).
        let dp2perp = cross(dp2, n);
        let dp1perp = cross(n, dp1);
        let t = dp2perp * duv1.x + dp1perp * duv2.x;
        let b = dp2perp * duv1.y + dp1perp * duv2.y;
        let scale = max(dot(t, t), dot(b, b));
        if (scale > 1e-30) {
            let inv = inverseSqrt(scale);
            let m = tangent_normal(normal_texel, material.flags.w);
            let perturbed = t * inv * m.x + b * inv * m.y + n * m.z;
            if (dot(perturbed, perturbed) > 1e-12) {
                n = normalize(perturbed);
            }
        }
    }

    // Untextured parts take the instance's tint (props of the world's far rungs are coloured so).
    var albedo = srgb_to_linear(material.color.rgb * in.tint.rgb);
    var alpha = 1.0;
    if (textured && has_uv && material.flags.x != 0u) {
        let texel = read_channels(diffuse_texel, material.flags.z);
        albedo = texel.rgb;
        alpha = texel.a;
    } else if (textured && material.part.y != 0u) {
        albedo = srgb_to_linear(in.color.rgb);
    }

    var lit: vec3<f32>;
    if (!sun_lit()) {
        // A light from the viewer, as in the software renderer: 0.3 + 0.7 cos in sRGB terms.
        let headlight = srgb_to_linear(vec3<f32>(0.3 + 0.7 * abs(dot(n, to_eye))));
        lit = albedo * headlight;
    } else {
        // The sun (or the moon) on the bumped normal, and the sky's and the ground's light around it.
        let facing = max(dot(n, frame.sun.xyz), 0.0);
        var sunlit = 1.0;
        if (facing > 0.0) {
            sunlit = shadow_at(in.world, n, distance);
        }
        let direct = facing * sunlit * frame.light.rgb;
        let ambient = mix(frame.ambient_down.rgb, frame.ambient_up.rgb, n.z * 0.5 + 0.5);
        lit = albedo * (direct + ambient + lamp_light(in.world, n));
        // Haze over distance, in the colour of the sky behind.
        let fog = 1.0 - exp(-distance * frame.sky.w);
        let view = -to_eye;
        lit = mix(lit, sky_color(vec3<f32>(view.xy, max(view.z, 0.0))), clamp(fog, 0.0, 1.0));
    }

    var out: Shaded;
    out.color = lit;
    out.alpha = alpha;
    out.highlighted = frame.highlight.x > 0.5 && u32(frame.highlight.x) - 1u == in.id;
    return out;
}

fn encode(c: vec3<f32>) -> vec3<f32> {
    if (frame.options.w > 0.5) {
        return linear_to_srgb(c);
    }
    return c;
}

// From linear light to what the target stores: exposed and tone mapped with the sun, highlighted
// if picked (after tone mapping, so the selection looks the same by day and night), then encoded.
fn finish(s: Shaded) -> vec3<f32> {
    var c = s.color;
    if (sun_lit()) {
        c = tone_map(c * frame.light.w);
    }
    if (s.highlighted) {
        c = mix(c, frame.highlight.yzw, 0.45);
    }
    return encode(c);
}

@fragment
fn fs_mesh(in: VertexOut) -> @location(0) vec4<f32> {
    let s = shade(in);
    return vec4<f32>(finish(s), 1.0);
}

// Cut-out with alpha to coverage: alpha is sharpened to about a pixel so edges stay crisp and
// antialiased; without multisampling the threshold alone decides.
@fragment
fn fs_cutout(in: VertexOut) -> @location(0) vec4<f32> {
    let s = shade(in);
    let width = max(fwidth(s.alpha), 1e-4);
    let a = clamp((s.alpha - 0.5) / width + 0.5, 0.0, 1.0);
    if (a <= 0.0) {
        discard;
    }
    return vec4<f32>(finish(s), a);
}

@fragment
fn fs_cutout_hard(in: VertexOut) -> @location(0) vec4<f32> {
    let s = shade(in);
    if (s.alpha < 0.5) {
        discard;
    }
    return vec4<f32>(finish(s), 1.0);
}

@fragment
fn fs_blend(in: VertexOut) -> @location(0) vec4<f32> {
    let s = shade(in);
    if (s.alpha < 0.004) {
        discard;
    }
    return vec4<f32>(finish(s), s.alpha);
}

// Water: small waves made up here (the game's own water textures are not used), the sky they
// reflect, the sun's glint, and a deep colour under them that lets shallow ground show through.
fn wave_normal(p: vec2<f32>, t: f32, distance: f32) -> vec3<f32> {
    // A few directional waves; far away they flatten out, as they would on screen.
    var slope = vec2<f32>(0.0);
    var dirs = array<vec2<f32>, 4>(vec2<f32>(0.87, 0.5), vec2<f32>(-0.42, 0.91), vec2<f32>(0.2, -0.98), vec2<f32>(-0.95, -0.3));
    var lengths = array<f32, 4>(9.0, 5.3, 3.1, 1.9);
    for (var i = 0; i < 4; i++) {
        let k = 6.2831853 / lengths[i];
        let phase = dot(dirs[i], p) * k + t * sqrt(9.81 * k);
        slope += dirs[i] * cos(phase) * 0.08 * k * lengths[i] / 9.0;
    }
    let calm = clamp(1.0 - distance / 1500.0, 0.15, 1.0);
    return normalize(vec3<f32>(-slope * calm, 1.0));
}

@fragment
fn fs_water(in: VertexOut) -> @location(0) vec4<f32> {
    let to_eye_raw = frame.eye.xyz - in.world;
    let distance = length(to_eye_raw);
    let v = to_eye_raw / max(distance, 1e-6);
    var c: vec3<f32>;
    var alpha = 0.92;
    if (!sun_lit()) {
        c = vec3<f32>(0.05, 0.25, 0.35);
    } else {
        var n = wave_normal(in.world.xy, frame.lamps.w, distance);
        if (v.z < 0.0) {
            n = -n; // seen from under the water
        }
        let cos_view = max(dot(n, v), 0.0);
        let fresnel = 0.02 + 0.98 * pow(1.0 - cos_view, 5.0);
        let r = reflect(-v, n);
        let reflected = sky_color(vec3<f32>(r.xy, abs(r.z)));
        let deep = vec3<f32>(0.010, 0.045, 0.055) * (frame.ambient_up.rgb + frame.light.rgb * max(frame.sun.z, 0.0) * 0.35);
        let glint = pow(max(dot(r, frame.sun.xyz), 0.0), 600.0) * frame.light.rgb * 8.0;
        c = mix(deep, reflected, fresnel) + glint;
        alpha = mix(0.78, 1.0, fresnel);
        let fog = 1.0 - exp(-distance * frame.sky.w);
        c = mix(c, sky_color(vec3<f32>(-v.xy, max(-v.z, 0.0))), clamp(fog, 0.0, 1.0));
    }
    var s: Shaded;
    s.color = c;
    s.alpha = alpha;
    s.highlighted = frame.highlight.x > 0.5 && u32(frame.highlight.x) - 1u == in.id;
    return vec4<f32>(finish(s), alpha);
}

// Glows and markers of lights: one camera-facing square per light, from a buffer of lights.
struct GlowIn {
    @location(0) position: vec3<f32>,
    @location(1) size: f32,
    @location(2) color: vec4<f32>,
    @location(3) hours: u32,
    @location(4) strength: f32,
    @location(5) flags: u32,
    @builtin(vertex_index) corner: u32,
};

struct GlowOut {
    @builtin(position) clip: vec4<f32>,
    @location(0) uv: vec2<f32>,
    @location(1) color: vec4<f32>,
};

fn corner_of(index: u32) -> vec2<f32> {
    var corners = array<vec2<f32>, 6>(
        vec2<f32>(-1.0, -1.0), vec2<f32>(1.0, -1.0), vec2<f32>(1.0, 1.0),
        vec2<f32>(-1.0, -1.0), vec2<f32>(1.0, 1.0), vec2<f32>(-1.0, 1.0));
    return corners[index % 6u];
}

fn hidden() -> GlowOut {
    var out: GlowOut;
    out.clip = vec4<f32>(0.0, 0.0, -1.0, 1.0); // outside the depth range: nothing drawn
    out.uv = vec2<f32>(0.0);
    out.color = vec4<f32>(0.0);
    return out;
}

// A square of radius metres around a light, pulled a little towards the camera so the lamp's
// own glass or shade does not hide it.
fn sprite(position: vec3<f32>, radius: f32, corner: vec2<f32>, distance: f32) -> vec4<f32> {
    let towards = (frame.eye.xyz - position) / max(distance, 1e-4);
    let pulled = position + towards * min(0.8, distance * 0.25);
    let world = pulled + (frame.camera_right.xyz * corner.x + frame.camera_up.xyz * corner.y) * radius;
    return frame.view_proj * vec4<f32>(world, 1.0);
}

@vertex
fn vs_glow(v: GlowIn) -> GlowOut {
    let hour = u32(frame.lamps.x) % 24u;
    let lit = f32((v.hours >> hour) & 1u) * frame.lamps.y;
    if (lit <= 0.001) {
        return hidden();
    }
    let distance = length(frame.eye.xyz - v.position);
    // Never smaller than about two pixels; the smaller it would be, the less bright, so a far
    // field of lamps sparkles rather than turning into a white sheet.
    let metres_per_pixel = distance / max(frame.lamps.z, 1.0);
    let radius = max(v.size, metres_per_pixel * 1.8);
    let shrink = clamp(v.size / radius, 0.18, 1.0);
    let corner = corner_of(v.corner);
    var out: GlowOut;
    out.clip = sprite(v.position, radius, corner, distance);
    out.uv = corner;
    out.color = vec4<f32>(srgb_to_linear(v.color.rgb) * v.strength * lit * shrink, 1.0);
    return out;
}

@fragment
fn fs_glow(in: GlowOut) -> @location(0) vec4<f32> {
    let r2 = dot(in.uv, in.uv);
    if (r2 >= 1.0) {
        discard;
    }
    // A bright core and a soft halo, added to what is there.
    let f = exp(-r2 * 10.0) * 1.4 + exp(-r2 * 3.0) * 0.35;
    let c = tone_map(in.color.rgb * f * 2.0);
    return vec4<f32>(encode(c), 0.0);
}

@vertex
fn vs_marker(v: GlowIn) -> GlowOut {
    let distance = length(frame.eye.xyz - v.position);
    // Far lights are only marked near the camera, or the whole map would be covered.
    if ((v.flags & 1u) != 0u && distance > 600.0) {
        return hidden();
    }
    let metres_per_pixel = distance / max(frame.lamps.z, 1.0);
    let corner = corner_of(v.corner);
    var out: GlowOut;
    out.clip = sprite(v.position, metres_per_pixel * 6.0, corner, distance);
    out.uv = corner;
    out.color = vec4<f32>(srgb_to_linear(v.color.rgb), 1.0);
    return out;
}

@fragment
fn fs_marker(in: GlowOut) -> @location(0) vec4<f32> {
    // A diamond in the light's colour with a dark rim, readable on any background.
    let d = abs(in.uv.x) + abs(in.uv.y);
    if (d > 1.0) {
        discard;
    }
    let rim = smoothstep(0.62, 0.72, d);
    let c = mix(max(in.color.rgb, vec3<f32>(0.25)), vec3<f32>(0.02), rim);
    return vec4<f32>(encode(c), 1.0);
}

// The ID pass: which instance covers each pixel, and how far away it is.
struct PickOut {
    @location(0) id: u32,
    @location(1) distance: f32,
};

@fragment
fn fs_pick(in: VertexOut) -> PickOut {
    var out: PickOut;
    out.id = in.id + 1u;
    out.distance = length(in.world - frame.eye.xyz);
    return out;
}

@fragment
fn fs_pick_cutout(in: VertexOut) -> PickOut {
    let texel = sample_diffuse(in.material, in.uv);
    let material = material_at(in.material);
    if (frame.options.x > 0.5 && material.part.x != 0u && material.flags.x != 0u && read_channels(texel, material.flags.z).a < 0.5) {
        discard;
    }
    var out: PickOut;
    out.id = in.id + 1u;
    out.distance = length(in.world - frame.eye.xyz);
    return out;
}

// The sky: one triangle over the whole view at the far plane (depth 0), drawn only where
// nothing else was, each pixel looking along its view ray.
struct SkyOut {
    @builtin(position) clip: vec4<f32>,
    @location(0) ndc: vec2<f32>,
};

@vertex
fn vs_sky(@builtin(vertex_index) index: u32) -> SkyOut {
    let xy = vec2<f32>(f32((index << 1u) & 2u), f32(index & 2u)) * 2.0 - vec2<f32>(1.0);
    var out: SkyOut;
    out.clip = vec4<f32>(xy, 0.0, 1.0);
    out.ndc = xy;
    return out;
}

@fragment
fn fs_sky(in: SkyOut) -> @location(0) vec4<f32> {
    let near = frame.inverse_view_proj * vec4<f32>(in.ndc, 1.0, 1.0);
    let dir = normalize(near.xyz / near.w - frame.eye.xyz);
    return vec4<f32>(encode(tone_map(sky_full(dir) * frame.light.w)), 1.0);
}

// The shadow passes: depth from the sun, for one cascade at a time (its matrix in binding 3).
struct Caster {
    view_proj: mat4x4<f32>,
};

@group(2) @binding(3) var<uniform> caster: Caster;

struct ShadowOut {
    @builtin(position) clip: vec4<f32>,
    @location(0) uv: vec2<f32>,
    @location(1) @interpolate(flat) material: u32,
};

@vertex
fn vs_shadow(v: VertexIn) -> ShadowOut {
    let inst = instances[instance_of(v.instance)];
    var out: ShadowOut;
    out.clip = caster.view_proj * vec4<f32>(transform_point(inst, v.position), 1.0);
    out.uv = v.uv;
    out.material = material_of(v.instance);
    return out;
}

// Leaves and fences cast the shadow of what their alpha keeps.
@fragment
fn fs_shadow_cutout(in: ShadowOut) {
    let texel = sample_diffuse(in.material, in.uv);
    let material = material_at(in.material);
    if (material.part.x != 0u && material.flags.x != 0u && read_channels(texel, material.flags.z).a < 0.5) {
        discard;
    }
}

struct WireOut {
    @builtin(position) clip: vec4<f32>,
};

@vertex
fn vs_wire(v: VertexIn) -> WireOut {
    let inst = instances[instance_of(v.instance)];
    let world = transform_point(inst, v.position);
    var clip = frame.view_proj * vec4<f32>(world, 1.0);
    // Pull edges slightly towards the viewer (reversed depth: larger is nearer), by a fraction of their depth.
    clip.z = clip.z * (1.0 + frame.options.z);
    var out: WireOut;
    out.clip = clip;
    return out;
}

@fragment
fn fs_wire() -> @location(0) vec4<f32> {
    return frame.wire_color;
}

// Overlay lines (a skeleton): drawn over everything, in their own colours.
struct LineIn {
    @location(0) position: vec3<f32>,
    @location(1) color: vec4<f32>,
};

struct LineOut {
    @builtin(position) clip: vec4<f32>,
    @location(0) color: vec4<f32>,
};

@vertex
fn vs_line(v: LineIn) -> LineOut {
    var out: LineOut;
    out.clip = frame.view_proj * vec4<f32>(v.position, 1.0);
    out.color = v.color;
    return out;
}

@fragment
fn fs_line(in: LineOut) -> @location(0) vec4<f32> {
    return vec4<f32>(in.color.rgb, 1.0);
}

struct GridOut {
    @builtin(position) clip: vec4<f32>,
    @location(0) world: vec2<f32>,
};

@vertex
fn vs_grid(@builtin(vertex_index) index: u32) -> GridOut {
    var corners = array<vec2<f32>, 6>(
        vec2<f32>(-1.0, -1.0), vec2<f32>(1.0, -1.0), vec2<f32>(1.0, 1.0),
        vec2<f32>(-1.0, -1.0), vec2<f32>(1.0, 1.0), vec2<f32>(-1.0, 1.0));
    let xy = frame.grid_center.xy + corners[index] * frame.grid.z;
    var out: GridOut;
    out.clip = frame.view_proj * vec4<f32>(xy, frame.grid.x, 1.0);
    out.world = xy;
    return out;
}

fn grid_lines(p: vec2<f32>, spacing: f32) -> f32 {
    let q = p / spacing;
    let width = fwidth(q);
    let g = abs(fract(q - 0.5) - 0.5) / max(width, vec2<f32>(1e-6));
    return 1.0 - min(min(g.x, g.y), 1.0);
}

@fragment
fn fs_grid(in: GridOut) -> @location(0) vec4<f32> {
    let spacing = frame.grid.y;
    let minor = grid_lines(in.world, spacing);
    let major = grid_lines(in.world, spacing * 10.0);
    let offset = in.world - frame.grid_center.xy;
    let fade = 1.0 - smoothstep(0.6, 1.0, length(offset) / frame.grid.z);
    let alpha = max(minor * 0.25, major * 0.6) * fade * frame.grid.w;
    // Axes through the centre in red (X) and green (Y).
    let width = fwidth(in.world);
    let on_x = 1.0 - min(abs(offset.y) / max(width.y, 1e-6), 1.0);
    let on_y = 1.0 - min(abs(offset.x) / max(width.x, 1e-6), 1.0);
    var color = vec3<f32>(0.62, 0.62, 0.66);
    var a = alpha;
    if (on_x > 0.0) {
        color = mix(color, vec3<f32>(0.85, 0.3, 0.3), on_x);
        a = max(a, on_x * 0.8 * fade * frame.grid.w);
    }
    if (on_y > 0.0) {
        color = mix(color, vec3<f32>(0.35, 0.75, 0.35), on_y);
        a = max(a, on_y * 0.8 * fade * frame.grid.w);
    }
    return vec4<f32>(color * a, a);
}

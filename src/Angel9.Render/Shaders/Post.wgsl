// Angel9 post-processing: bloom. The scene, as drawn (tone mapped, sRGB-encoded unless the
// target encodes itself), is thresholded at half size, blurred down a chain of smaller images
// and back up (the "dual filter"), and added to the scene where it is bright.

struct Post {
    // xy: one texel of the source in UV, z: threshold (linear), w: strength
    params: vec4<f32>,
    // x: 1 when the scene holds sRGB-encoded values to decode (and the output must be encoded)
    flags: vec4<f32>,
};

@group(0) @binding(0) var source: texture_2d<f32>;
@group(0) @binding(1) var linear_sampler: sampler;
@group(0) @binding(2) var<uniform> post: Post;
@group(0) @binding(3) var glow: texture_2d<f32>;

struct FullOut {
    @builtin(position) clip: vec4<f32>,
    @location(0) uv: vec2<f32>,
};

@vertex
fn vs_full(@builtin(vertex_index) index: u32) -> FullOut {
    let xy = vec2<f32>(f32((index << 1u) & 2u), f32(index & 2u));
    var out: FullOut;
    out.clip = vec4<f32>(xy * 2.0 - vec2<f32>(1.0), 0.0, 1.0);
    out.uv = vec2<f32>(xy.x, 1.0 - xy.y);
    return out;
}

fn to_linear(c: vec3<f32>) -> vec3<f32> {
    if (post.flags.x < 0.5) {
        return c;
    }
    let low = c / 12.92;
    let high = pow((c + vec3<f32>(0.055)) / 1.055, vec3<f32>(2.4));
    return select(high, low, c <= vec3<f32>(0.04045));
}

fn to_output(c: vec3<f32>) -> vec3<f32> {
    if (post.flags.x < 0.5) {
        return c;
    }
    let x = clamp(c, vec3<f32>(0.0), vec3<f32>(1.0));
    let low = x * 12.92;
    let high = 1.055 * pow(x, vec3<f32>(1.0 / 2.4)) - vec3<f32>(0.055);
    return select(high, low, x <= vec3<f32>(0.0031308));
}

// Half size, four taps, and only what is brighter than the threshold (softly).
@fragment
fn fs_bright(in: FullOut) -> @location(0) vec4<f32> {
    let d = post.params.xy;
    var c = to_linear(textureSampleLevel(source, linear_sampler, in.uv + vec2<f32>(-d.x, -d.y), 0.0).rgb);
    c += to_linear(textureSampleLevel(source, linear_sampler, in.uv + vec2<f32>(d.x, -d.y), 0.0).rgb);
    c += to_linear(textureSampleLevel(source, linear_sampler, in.uv + vec2<f32>(-d.x, d.y), 0.0).rgb);
    c += to_linear(textureSampleLevel(source, linear_sampler, in.uv + vec2<f32>(d.x, d.y), 0.0).rgb);
    c *= 0.25;
    let brightness = max(c.r, max(c.g, c.b));
    let knee = post.params.z * 0.5;
    let soft = clamp(brightness - post.params.z + knee, 0.0, 2.0 * knee);
    let weight = max(soft * soft / (4.0 * knee + 1e-4), brightness - post.params.z) / max(brightness, 1e-4);
    return vec4<f32>(c * max(weight, 0.0), 1.0);
}

// Dual filter, down: the centre and four diagonal neighbours half a texel out.
@fragment
fn fs_down(in: FullOut) -> @location(0) vec4<f32> {
    let d = post.params.xy;
    var c = textureSampleLevel(source, linear_sampler, in.uv, 0.0).rgb * 4.0;
    c += textureSampleLevel(source, linear_sampler, in.uv + vec2<f32>(-d.x, -d.y), 0.0).rgb;
    c += textureSampleLevel(source, linear_sampler, in.uv + vec2<f32>(d.x, -d.y), 0.0).rgb;
    c += textureSampleLevel(source, linear_sampler, in.uv + vec2<f32>(-d.x, d.y), 0.0).rgb;
    c += textureSampleLevel(source, linear_sampler, in.uv + vec2<f32>(d.x, d.y), 0.0).rgb;
    return vec4<f32>(c / 8.0, 1.0);
}

// Dual filter, up: eight taps around, added onto the level below's own picture.
@fragment
fn fs_up(in: FullOut) -> @location(0) vec4<f32> {
    let d = post.params.xy;
    var c = textureSampleLevel(source, linear_sampler, in.uv + vec2<f32>(-2.0 * d.x, 0.0), 0.0).rgb;
    c += textureSampleLevel(source, linear_sampler, in.uv + vec2<f32>(2.0 * d.x, 0.0), 0.0).rgb;
    c += textureSampleLevel(source, linear_sampler, in.uv + vec2<f32>(0.0, -2.0 * d.y), 0.0).rgb;
    c += textureSampleLevel(source, linear_sampler, in.uv + vec2<f32>(0.0, 2.0 * d.y), 0.0).rgb;
    c += textureSampleLevel(source, linear_sampler, in.uv + vec2<f32>(-d.x, -d.y), 0.0).rgb * 2.0;
    c += textureSampleLevel(source, linear_sampler, in.uv + vec2<f32>(d.x, -d.y), 0.0).rgb * 2.0;
    c += textureSampleLevel(source, linear_sampler, in.uv + vec2<f32>(-d.x, d.y), 0.0).rgb * 2.0;
    c += textureSampleLevel(source, linear_sampler, in.uv + vec2<f32>(d.x, d.y), 0.0).rgb * 2.0;
    return vec4<f32>(c / 12.0, 1.0);
}

// The scene with its glow added.
@fragment
fn fs_composite(in: FullOut) -> @location(0) vec4<f32> {
    let scene = to_linear(textureSampleLevel(source, linear_sampler, in.uv, 0.0).rgb);
    let bloom = textureSampleLevel(glow, linear_sampler, in.uv, 0.0).rgb;
    return vec4<f32>(to_output(scene + bloom * post.params.w), 1.0);
}

// One bind group per material: its values and its two textures. Draws switch groups per material.
@group(0) @binding(2) var<storage, read> visible: array<u32>;

@group(1) @binding(0) var<uniform> material_values: Material;
@group(1) @binding(1) var diffuse_map: texture_2d<f32>;
@group(1) @binding(2) var normal_map: texture_2d<f32>;
@group(1) @binding(3) var map_sampler: sampler;

fn instance_of(i: u32) -> u32 {
    return visible[i];
}

fn material_of(i: u32) -> u32 {
    return 0u;
}

fn material_at(id: u32) -> Material {
    return material_values;
}

fn sample_diffuse(id: u32, uv: vec2<f32>) -> vec4<f32> {
    return textureSample(diffuse_map, map_sampler, uv);
}

fn sample_normal(id: u32, uv: vec2<f32>) -> vec4<f32> {
    return textureSample(normal_map, map_sampler, uv);
}

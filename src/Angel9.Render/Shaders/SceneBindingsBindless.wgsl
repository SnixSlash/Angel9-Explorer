// Every texture in one binding array and every material in one table, bound once: each visible
// entry names its instance and its material, so draws never switch bind groups.
// TEXTURE_COUNT is filled in when the shader is loaded.
@group(0) @binding(2) var<storage, read> visible: array<vec2<u32>>;

@group(1) @binding(0) var textures: binding_array<texture_2d<f32>, TEXTURE_COUNT>;
@group(1) @binding(1) var map_sampler: sampler;
@group(1) @binding(2) var<storage, read> materials: array<Material>;

fn instance_of(i: u32) -> u32 {
    return visible[i].x;
}

fn material_of(i: u32) -> u32 {
    return visible[i].y;
}

fn material_at(id: u32) -> Material {
    return materials[id];
}

fn sample_diffuse(id: u32, uv: vec2<f32>) -> vec4<f32> {
    return textureSample(textures[materials[id].slots.x], map_sampler, uv);
}

fn sample_normal(id: u32, uv: vec2<f32>) -> vec4<f32> {
    return textureSample(textures[materials[id].slots.y], map_sampler, uv);
}

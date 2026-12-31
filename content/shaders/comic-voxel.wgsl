// French-comic cel shader for small-cube voxel architecture (StoneRoadMap voxel build).
//
// Combines Direction B's three-band graphic cel lighting (matching shaders/stone-faces.wgsl) with
// LOD-aware per-cube and ashlar-patch tonal variation, cool indigo-slate crevice occlusion from
// Engine vertex occlusion (Voxel.ConfigureVertexOcclusion), and optional half-cube mortar seam
// bands (2.5-3.1 cm crisp dark mortar recessed into one half of a 6.25 cm seam voxel).
//
// material.parameters[0]: x per-cube tone amplitude, y per-patch tone amplitude, z cavity grime strength, w seed.
// material.parameters[1]: comic cel shading: x strength (0..1; 0 = standard_shade), y shadow cutoff, z highlight cutoff, w softness.
// material.parameters[2]: comic cel levels: x shadow floor, y calm midtone level, z highlight boost, w cool shadow shift.
// material.parameters[3]: x patch length (cubes), y patch height (cubes),
//                         z >= 0: odd-cube chance (w = odd-cube shade);
//                         z < 0: half-cube mortar seam: floor(-z) = mask (1 v-band, 2 u-band, 3 both),
//                                fract(-z) = seam width fraction of 1 cube (e.g. 0.44 = 2.75 cm), w = seam darkness (0..1).

#import rusty::types::Surface
#import rusty::material::material
#import rusty::shade::standard_shade
#ifdef GUIDES
#import rusty::shade::guided
#endif
#import rusty::lighting::standard_radiance
#import rusty::finish::finish

fn cell_hash(cell: vec2<f32>, seed: f32) -> f32 {
    var h = bitcast<u32>(i32(cell.x)) * 0x9E3779B1u ^ bitcast<u32>(i32(cell.y)) * 0x85EBCA77u ^ u32(seed) * 0xC2B2AE3Du;
    h = (h ^ (h >> 15u)) * 0x2C1B3C6Du;
    h = (h ^ (h >> 12u)) * 0x297A2D39u;
    return f32((h ^ (h >> 15u)) >> 8u) / 16777216.0;
}

// Staggered horizontal courses of cubes sharing a subtle dressed-stone tone.
fn course_hash(cell: vec2<f32>, size: vec2<f32>, seed: f32) -> f32 {
    let row = floor(cell.y / size.y);
    let slide = floor(cell_hash(vec2<f32>(row, 7.0), seed) * size.x * 2.0);
    let along = (cell.x + slide) / size.x;
    let run = floor(along);
    let borrow = cell_hash(vec2<f32>(run, row), seed + 3.0) * 0.45;
    return cell_hash(vec2<f32>(run - select(0.0, 1.0, fract(along) < borrow), row), seed + 5.0);
}

fn seam_band(coord: f32, center: f32, half_width: f32, pixel_width: f32) -> f32 {
    let f = fract(coord);
    let dist = abs(f - center);
    // Keep the mortar line crisp up close and at least ~1 px wide at range so joints never break into speckles.
    let eff_half = max(half_width, min(pixel_width * 0.65, 0.42));
    let aa = max(pixel_width * 0.75, 0.035);
    return 1.0 - smoothstep(eff_half - aa, eff_half + aa, dist);
}

fn comic_shade(surface: Surface) -> vec4<f32> {
    let cel = material.parameters[1];
    let strength = clamp(cel.x, 0.0, 1.0);
    if strength <= 0.0 {
        return standard_shade(surface);
    }
#ifdef GUIDES
    guided = surface;
#endif
#ifdef UNLIT
    return finish(surface.base, surface.world_position);
#else
    let incident = standard_radiance(vec3<f32>(1.0), surface.normal, surface.world_position,
        1.0, 0.0, surface.occlusion);
    let levels = material.parameters[2];
    let shadow_cut = cel.y;
    let high_cut = cel.z;
    let soft = max(cel.w, 1e-3);
    let shadow_floor = levels.x;
    let mid_level = levels.y;
    let high_boost = levels.z;
    let cool_shift = levels.w;

    let lum = dot(incident, vec3<f32>(0.2126, 0.7152, 0.0722));
    // Three graphic tonal bands: deep crushed shadow, calm flat midtone, and crisp warm torchlight pool.
    let to_mid = smoothstep(shadow_cut - soft, shadow_cut + soft, lum);
    let to_high = smoothstep(high_cut - soft, high_cut + soft, lum);
    let base_band = mix(shadow_floor, mid_level, to_mid);
    let lit_pool = max(lum * high_boost, mid_level * 1.45);
    let stepped_lum = mix(base_band, lit_pool, to_high);

    let chroma = incident / max(lum, 1e-4);
    let cool_tint = vec3<f32>(0.82, 0.84, 1.14);
    let shadow_weight = (1.0 - to_high) * cool_shift;
    var styled_chroma = mix(chroma, chroma * cool_tint, shadow_weight);
    let peak_soften = smoothstep(0.55, 1.8, stepped_lum) * to_high * 0.26;
    styled_chroma = mix(styled_chroma, vec3<f32>(1.05, 0.92, 0.78), peak_soften);
    let styled_light = mix(incident, styled_chroma * stepped_lum, strength);
    let radiance = surface.base.rgb * styled_light + surface.emission;
    return finish(vec4<f32>(radiance, surface.base.a), surface.world_position);
#endif
}

fn shade(surface: Surface) -> vec4<f32> {
    let tones = material.parameters[0];
    let patches = material.parameters[3];
    // Screen derivatives in uniform control flow for anti-sparkle LOD fade and crisp seam anti-aliasing.
    let du = max(fwidth(surface.uv.x), 1e-4);
    let dv = max(fwidth(surface.uv.y), 1e-4);
    let across = max(du, dv);

    var lit = surface;
    var color = surface.base.rgb;

    if tones.x > 0.0 || tones.y > 0.0 || patches.z > 0.0 {
        let cw = max(surface.cube_width, 1.0);
        let cell = floor(surface.uv / cw) * cw;
        let cubes_show = 1.0 - smoothstep(0.35, 1.15, across / cw);
        let patch_size = max(patches.xy, vec2<f32>(2.0, 2.0));
        let patches_show = 1.0 - smoothstep(0.35, 1.15, across / min(patch_size.x, patch_size.y));

        let by_cube = (cell_hash(cell, tones.w) - 0.5) * cubes_show;
        let by_patch = (course_hash(cell, patch_size, tones.w + 11.0) - 0.5) * patches_show;
        var tone = by_cube * tones.x + by_patch * tones.y;

        if patches.z > 0.0 && cell_hash(cell, tones.w + 37.0) < patches.z {
            tone += patches.w * cubes_show;
        }

        // Cool-dark / warm-pale tonal nudge so dressed stone stays painterly rather than noisy.
        let tint = select(vec3<f32>(0.90, 0.90, 1.06), vec3<f32>(1.04, 1.01, 0.96), tone > 0.0);
        color *= mix(vec3<f32>(1.0), tint, min(abs(tone) * 2.2, 1.0)) * max(1.0 + tone, 0.2);
    }

    // Tight half-cube mortar seam band (2.5-3.1 cm crisp dark mortar recessed into the [0.5..1.0) half of a 6.25 cm voxel).
    if patches.z < -0.5 {
        let encoded = -patches.z;
        let seam_axis = floor(encoded);
        let half_w = clamp(fract(encoded) * 0.5, 0.08, 0.48);
        let center = 0.75;
        var in_seam = 0.0;
        if seam_axis < 1.5 || seam_axis > 2.5 {
            in_seam = max(in_seam, seam_band(surface.uv.y, center, half_w, dv));
        }
        if seam_axis > 1.5 {
            in_seam = max(in_seam, seam_band(surface.uv.x, center, half_w, du));
        }
        let mortar_color = vec3<f32>(0.042, 0.038, 0.072);
        let weight = clamp(in_seam * clamp(patches.w, 0.0, 1.0), 0.0, 1.0);
        color = mix(color, mortar_color, weight);
        lit.occlusion *= mix(1.0, 0.42, weight);
    }

    // Cool indigo-slate cavity grime in cube corners and recessed relief seams.
    let hollow = clamp((1.0 - surface.occlusion) * tones.z, 0.0, 0.72);
    let grime = vec3<f32>(0.048, 0.044, 0.082);
    color = mix(color, grime, hollow);

    lit.base = vec4<f32>(color, surface.base.a);
    return comic_shade(lit);
}

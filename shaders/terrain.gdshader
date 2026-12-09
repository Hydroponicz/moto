// Terrain surface for the deformable plot.
// Vertex COLOR = soil colour (compaction / grass / mud / rut shading, from DeformableTerrain).
// UV2.x = moisture 0..1 (wet sheen, mud), UV2.y = puddle 0..1 (water filling muddy ruts).
// Works in Forward+ and Compatibility.
shader_type spatial;

uniform sampler2D detail_noise : source_color, filter_linear_mipmap, repeat_enable;
uniform float noise_scale = 0.35;
uniform float dry_roughness = 0.95;
uniform float wet_roughness = 0.7;
uniform float wet_darken = 0.12;
uniform float mud_bumps = 0.35;         // lumpy normal on wet mud
uniform float gloss_patches = 0.4;      // wet mud is shiny in patches, not all over
uniform vec3 puddle_tint : source_color = vec3(0.17, 0.125, 0.085);
uniform float puddle_roughness = 0.14;
uniform float puddle_specular = 0.2;
uniform float ripple_strength = 0.05;
uniform float ripple_speed = 0.04;

varying vec3 world_pos;
varying vec3 world_normal;
varying vec2 wet;

void vertex() {
	world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
	wet = UV2;
}

float noise_at(vec2 p) {
	return texture(detail_noise, p).r;
}

vec3 triplanar(vec3 p, vec3 n) {
	vec3 w = pow(abs(n), vec3(4.0));
	w /= (w.x + w.y + w.z);
	vec3 x = texture(detail_noise, p.zy * noise_scale).rgb;
	vec3 y = texture(detail_noise, p.xz * noise_scale).rgb;
	vec3 z = texture(detail_noise, p.xy * noise_scale).rgb;
	return x * w.x + y * w.y + z * w.z;
}

// World-space bump from the noise texture's slope.
vec3 bump(vec2 p, float scale, float strength) {
	float e = 0.02;
	float c = noise_at(p * scale);
	float dx = noise_at((p + vec2(e, 0.0)) * scale) - c;
	float dz = noise_at((p + vec2(0.0, e)) * scale) - c;
	return vec3(-dx, 0.0, -dz) * strength / e * 0.05;
}

void fragment() {
	float m = clamp(wet.x, 0.0, 1.0);
	float pud = clamp(wet.y, 0.0, 1.0);
	vec3 n = normalize(world_normal);

	vec3 col = COLOR.rgb * triplanar(world_pos, n);
	col *= 1.0 - wet_darken * m;
	float rough = mix(dry_roughness, wet_roughness, m * m);
	float patch = smoothstep(0.93, 0.99, noise_at(world_pos.xz * 0.07 + vec2(0.37, 0.61)));
	rough = clamp(rough - gloss_patches * patch * m * m, 0.05, 1.0);
	float spec = mix(0.35, 0.22, m);

	// Wet mud: soft lumps catch the light.
	n = normalize(n + bump(world_pos.xz, 1.6, mud_bumps * m * m));

	// Standing water in ruts: flat, dark, glossy, slowly rippling.
	if (pud > 0.001) {
		vec2 t = vec2(TIME * ripple_speed, TIME * ripple_speed * 0.7);
		vec3 ripple = bump(world_pos.xz + t, 3.0, ripple_strength) + bump(world_pos.xz * 1.7 - t, 3.0, ripple_strength * 0.6);
		vec3 water_n = normalize(vec3(0.0, 1.0, 0.0) + ripple);
		n = normalize(mix(n, water_n, pud));
		col = mix(col, puddle_tint, pud * 0.9);
		rough = mix(rough, puddle_roughness, pud);
		spec = mix(spec, puddle_specular, pud);
	}

	ALBEDO = col;
	ROUGHNESS = rough;
	SPECULAR = spec;
	NORMAL = normalize((VIEW_MATRIX * vec4(n, 0.0)).xyz);
}

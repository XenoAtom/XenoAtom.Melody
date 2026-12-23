#version 450

layout(location = 0) in vec3 WorldNormal;
layout(location = 1) in vec3 LocalNormal;
layout(location = 2) in vec2 FaceUv; // -1..1 on each face

layout(location = 0) out vec4 Color;

void main()
{
    // Each face has its own accent, on a dark panel lit by one light
    vec3 accent = mix(vec3(0.22, 0.86, 1.0), vec3(1.0, 0.42, 0.62), 0.5 + 0.5 * dot(LocalNormal, vec3(0.6, 0.3, 0.74)));
    float light = 0.35 + 0.65 * max(dot(normalize(WorldNormal), normalize(vec3(0.4, 0.7, 0.6))), 0.0);
    vec3 panel = mix(vec3(0.05, 0.10, 0.20), accent * 0.55, 0.5 + 0.5 * FaceUv.y);

    // A frame along the edges and a ring in the middle, smoothed over one pixel
    float edge = max(abs(FaceUv.x), abs(FaceUv.y));
    float ring = abs(length(FaceUv) - 0.5);
    float line = max(smoothstep(-fwidth(edge), fwidth(edge), edge - 0.92), 1.0 - smoothstep(0.05 - fwidth(ring), 0.05 + fwidth(ring), ring));

    Color = vec4(mix(panel * light, accent * (0.6 + 0.4 * light), line), 1.0);
}

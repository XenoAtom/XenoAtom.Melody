#version 450
#extension GL_EXT_samplerless_texture_functions : require

layout(set = 0, binding = 0) uniform texture2D Image;

layout(location = 0) out vec4 Color;

// The image is at the top left. The rest is black, and nobody sees through an image.
void main()
{
    ivec2 position = ivec2(gl_FragCoord.xy);
    bool isInside = all(lessThan(position, textureSize(Image, 0)));
    Color = vec4(isInside ? texelFetch(Image, position, 0).rgb : vec3(0.0), 1.0);
}

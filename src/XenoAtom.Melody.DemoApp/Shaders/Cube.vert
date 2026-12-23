#version 450

layout(location = 0) in vec3 Position;
layout(location = 1) in vec3 Normal;
layout(location = 2) in vec2 Uv;

layout(location = 0) out vec3 WorldNormal;
layout(location = 1) out vec3 LocalNormal;
layout(location = 2) out vec2 FaceUv;

layout(set = 0, binding = 0) uniform Transforms
{
    mat4 Model;
    mat4 ModelViewProjection;
};

void main()
{
    gl_Position = ModelViewProjection * vec4(Position, 1.0);
    WorldNormal = mat3(Model) * Normal;
    LocalNormal = Normal;
    FaceUv = Uv;
}

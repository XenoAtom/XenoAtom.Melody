// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using XenoAtom.Graphics;

namespace XenoAtom.Melody.DemoApp;

/// <summary>A cube that turns.</summary>
internal sealed class Cube : IDisposable
{
    private static readonly RgbaFloat s_background = new(0.03f, 0.05f, 0.09f, 1f);
    private static readonly Matrix4x4 s_view = Matrix4x4.CreateLookAt(new Vector3(0, 0, 5.2f), Vector3.Zero, Vector3.UnitY);

    private readonly long _start = Stopwatch.GetTimestamp();
    private readonly Swapchain _swapchain;
    private readonly GraphicsDevice _device;
    private readonly CommandBuffer _commands;
    private readonly DeviceBuffer _vertices;
    private readonly Pipeline _pipeline;

    internal Cube(Swapchain swapchain)
    {
        _swapchain = swapchain;
        _device = swapchain.Device;
        _commands = _device.CreateCommandBuffer();

        Vertex[] vertices = CreateVertices();
        _vertices = _device.CreateBuffer(new BufferDescription((uint)(vertices.Length * Unsafe.SizeOf<Vertex>()), BufferUsage.VertexBuffer));
        _device.UpdateBuffer(_vertices, 0, vertices);
        _pipeline = CreatePipeline();
    }

    /// <summary>Waits until an image is free, draws it and shows it. It returns without one when the surface has an event.</summary>
    internal void Draw()
    {
        if (_swapchain.Acquire() != SwapchainStatus.Success) return;

        float seconds = (float)Stopwatch.GetElapsedTime(_start).TotalSeconds;
        Matrix4x4 model = Matrix4x4.CreateRotationY(seconds * 0.9f) * Matrix4x4.CreateRotationX(0.45f + 0.25f * MathF.Sin(seconds * 0.6f));
        Matrix4x4 projection = Matrix4x4.CreatePerspectiveFieldOfView(0.8f, _swapchain.Width / (float)_swapchain.Height, 0.1f, 100f);

        _commands.Begin();
        _commands.SetFramebuffer(_swapchain.Framebuffer);
        _commands.SetFullViewports();
        _commands.SetFullScissorRects();
        _commands.ClearColorTarget(0, s_background);
        _commands.ClearDepthStencil(1f);
        _commands.SetPipeline(_pipeline);
        _commands.SetGraphicsResources(0, _commands.WriteTransient(new Transforms(model, model * s_view * projection)));
        _commands.SetVertexBuffer(0, _vertices);
        _commands.Draw(36);
        _commands.End();
        _device.Submit(_commands, _swapchain);
        _swapchain.Present();
    }

    public void Dispose()
    {
        _pipeline.Dispose();
        _vertices.Dispose();
        _commands.Dispose();
    }

    private Pipeline CreatePipeline()
    {
        // The pipeline keeps what it needs of them.
        using ResourceLayout layout = _device.CreateResourceLayout(new ResourceLayoutDescription(new ResourceLayoutElementDescription("Transforms", ResourceKind.UniformBuffer, ShaderStages.Vertex)));
        using Shader vertex = _device.CreateShader(new ShaderDescription(ShaderStages.Vertex, CompiledShaders.Shaders.Cube_vert));
        using Shader fragment = _device.CreateShader(new ShaderDescription(ShaderStages.Fragment, CompiledShaders.Shaders.Cube_frag));
        var input = new VertexLayoutDescription(
            (uint)Unsafe.SizeOf<Vertex>(),
            new VertexElementDescription("Position", VertexElementFormat.Float3),
            new VertexElementDescription("Normal", VertexElementFormat.Float3),
            new VertexElementDescription("Uv", VertexElementFormat.Float2));
        return _device.CreateGraphicsPipeline(new GraphicsPipelineDescription(
            BlendStateDescription.SingleOverrideBlend,
            DepthStencilStateDescription.DepthOnlyLessEqual,
            RasterizerStateDescription.CullNone,
            PrimitiveTopology.TriangleList,
            new ShaderSetDescription([input], [vertex, fragment]),
            layout,
            _swapchain.OutputDescription));
    }

    private static Vertex[] CreateVertices()
    {
        ReadOnlySpan<Vector2> corners = [new(-1, -1), new(1, -1), new(1, 1), new(-1, -1), new(1, 1), new(-1, 1)];
        ReadOnlySpan<Vector3> normals = [Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ];
        var vertices = new Vertex[normals.Length * corners.Length];
        int index = 0;
        foreach (Vector3 normal in normals)
        {
            Vector3 up = normal.Y != 0 ? Vector3.UnitZ : Vector3.UnitY;
            Vector3 right = Vector3.Cross(up, normal);
            foreach (Vector2 corner in corners) vertices[index++] = new Vertex(normal + right * corner.X + up * corner.Y, normal, corner);
        }
        return vertices;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Vertex(Vector3 Position, Vector3 Normal, Vector2 Uv);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Transforms(Matrix4x4 Model, Matrix4x4 ModelViewProjection);
}

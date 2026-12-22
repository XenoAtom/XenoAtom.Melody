// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using XenoAtom.Graphics;

namespace XenoAtom.Melody.DemoApp;

/// <summary>
/// Renders a spinning cube with XenoAtom.Graphics. In the sandbox of the application, the Vulkan device is Lavapipe.
/// </summary>
public sealed class CubeFrameSource : IDemoFrameSource
{
    private static readonly RgbaFloat Background = new(0.03f, 0.05f, 0.09f, 1f);

    private readonly List<IDisposable> _resources = [];
    private readonly GraphicsDevice _device;
    private readonly MelodySurfaceSwapchain _swapchain;
    private readonly CommandBuffer _commands;
    private readonly DeviceBuffer _vertices;
    private readonly Pipeline _pipeline;
    private readonly Matrix4x4 _viewProjection;

    /// <summary>
    /// Creates the device and the resources of the cube.
    /// </summary>
    /// <param name="width">Surface width in pixels.</param>
    /// <param name="height">Surface height in pixels.</param>
    /// <exception cref="GraphicsException">There is no Vulkan 1.3 device, or it failed.</exception>
    /// <exception cref="DllNotFoundException">The Vulkan loader is not installed.</exception>
    public CubeFrameSource(int width, int height)
    {
        try
        {
            var manager = Track(GraphicsManager.Create());
            var adapter = manager.GetBestAdapter();
            Description = $"XenoAtom.Graphics on {adapter}";

            _device = Track(adapter.CreateDevice(new GraphicsDeviceOptions { PreferStandardClipSpaceYDirection = true }));
            _swapchain = Track(new MelodySurfaceSwapchain(_device, width, height));
            _commands = Track(_device.CreateCommandBuffer());

            var vertices = CreateVertices();
            _vertices = Track(_device.CreateBuffer(new BufferDescription((uint)(vertices.Length * Unsafe.SizeOf<Vertex>()), BufferUsage.VertexBuffer)));
            _device.UpdateBuffer(_vertices, 0, vertices);

            var layout = Track(_device.CreateResourceLayout(new ResourceLayoutDescription(
                new ResourceLayoutElementDescription("Transforms", ResourceKind.UniformBuffer, ShaderStages.Vertex))));
            var shaders = new ShaderSetDescription(
                [
                    new VertexLayoutDescription(
                        (uint)Unsafe.SizeOf<Vertex>(),
                        new VertexElementDescription("Position", VertexElementFormat.Float3),
                        new VertexElementDescription("Normal", VertexElementFormat.Float3),
                        new VertexElementDescription("Uv", VertexElementFormat.Float2)),
                ],
                [
                    Track(_device.CreateShader(new ShaderDescription(ShaderStages.Vertex, CompiledShaders.Shaders.Cube_vert))),
                    Track(_device.CreateShader(new ShaderDescription(ShaderStages.Fragment, CompiledShaders.Shaders.Cube_frag))),
                ]);
            _pipeline = Track(_device.CreateGraphicsPipeline(new GraphicsPipelineDescription(
                BlendStateDescription.SingleOverrideBlend,
                DepthStencilStateDescription.DepthOnlyLessEqual,
                RasterizerStateDescription.CullNone,
                PrimitiveTopology.TriangleList,
                shaders,
                layout,
                _swapchain.OutputDescription)));

            _viewProjection = Matrix4x4.CreateLookAt(new Vector3(0, 0, 5.2f), Vector3.Zero, Vector3.UnitY) *
                Matrix4x4.CreatePerspectiveFieldOfView(0.8f, width / (float)height, 0.1f, 100f);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public string Description { get; }

    /// <inheritdoc />
    public byte[] Render(TimeSpan time)
    {
        var seconds = (float)time.TotalSeconds;
        var model = Matrix4x4.CreateRotationY(seconds * 0.9f) * Matrix4x4.CreateRotationX(0.45f + 0.25f * MathF.Sin(seconds * 0.6f));

        _swapchain.Acquire();
        _commands.Begin();
        _commands.SetFramebuffer(_swapchain.Framebuffer);
        _commands.SetFullViewports();
        _commands.SetFullScissorRects();
        _commands.ClearColorTarget(0, Background);
        _commands.ClearDepthStencil(1f);
        _commands.SetPipeline(_pipeline);
        _commands.SetGraphicsResources(0, _commands.WriteTransient(new Transforms(model, model * _viewProjection)));
        _commands.SetVertexBuffer(0, _vertices);
        _commands.Draw(36);
        _commands.End();
        _device.Submit(_commands, _swapchain);
        _swapchain.Present();
        return _swapchain.Pixels;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        // In reverse order: the device and its manager are the last ones
        for (var i = _resources.Count - 1; i >= 0; i--)
        {
            _resources[i].Dispose();
        }
        _resources.Clear();
    }

    private T Track<T>(T resource) where T : IDisposable
    {
        _resources.Add(resource);
        return resource;
    }

    private static Vertex[] CreateVertices()
    {
        ReadOnlySpan<Vector2> corners = [new(-1, -1), new(1, -1), new(1, 1), new(-1, -1), new(1, 1), new(-1, 1)];
        ReadOnlySpan<Vector3> normals = [Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ];
        var vertices = new Vertex[normals.Length * corners.Length];
        var index = 0;
        foreach (var normal in normals)
        {
            var up = normal.Y != 0 ? Vector3.UnitZ : Vector3.UnitY;
            var right = Vector3.Cross(up, normal);
            foreach (var corner in corners)
            {
                vertices[index++] = new Vertex(normal + right * corner.X + up * corner.Y, normal, corner);
            }
        }
        return vertices;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Vertex(Vector3 Position, Vector3 Normal, Vector2 Uv);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Transforms(Matrix4x4 Model, Matrix4x4 ModelViewProjection);
}

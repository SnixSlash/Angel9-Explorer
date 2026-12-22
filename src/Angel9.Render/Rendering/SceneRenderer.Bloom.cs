using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using Silk.NET.WebGPU;
using Buffer = Silk.NET.WebGPU.Buffer;

namespace Angel9.Render.Rendering;

/// <summary>
/// Bloom: the frame is drawn into an image of its own, whose bright parts are blurred down a
/// chain of five ever smaller half-float images and back up, then added to it on the way to the
/// target. Lamps at night, the sun's glint on water and the sky round the sun glow.
/// </summary>
public sealed unsafe partial class SceneRenderer
{
    private const int BloomLevels = 5;
    private const float BloomThreshold = 0.72f;
    private const float BloomStrength = 0.75f;

    private ShaderModule* _postShader;
    private BindGroupLayout* _postLayout;
    private PipelineLayout* _postPipelineLayout;
    private Sampler* _clampSampler;
    private RenderPipeline* _bright;
    private RenderPipeline* _down;
    private RenderPipeline* _up;
    private readonly Dictionary<TextureFormat, Pointer<RenderPipeline>> _composite = [];
    private BloomTargets? _bloom;

    /// <summary>The scene's own image when bloom is on (the main pass resolves into it), or null.</summary>
    private TextureView* BloomSceneView => _bloom is null ? null : _bloom.SceneView;

    /// <summary>Makes the bloom images for a size and format if they are not made yet.</summary>
    private void EnsureBloom(TextureFormat format, int width, int height)
    {
        if (_postShader is null)
        {
            CreatePostPipelines();
        }

        if (_bloom is null || !_bloom.Fits(format, width, height))
        {
            _bloom?.Dispose();
            _bloom = new BloomTargets(this, format, width, height);
        }
    }

    private void CreatePostPipelines()
    {
        nint code = Marshal.StringToCoTaskMemUTF8(ReadShaderSource("Post"));
        try
        {
            var wgsl = new ShaderModuleWGSLDescriptor { Chain = new ChainedStruct { SType = SType.ShaderModuleWgslDescriptor }, Code = (byte*)code };
            var descriptor = new ShaderModuleDescriptor { NextInChain = (ChainedStruct*)&wgsl };
            _postShader = _api.DeviceCreateShaderModule(_device.Device, &descriptor);
        }
        finally
        {
            Marshal.FreeCoTaskMem(code);
        }

        BindGroupLayoutEntry* entries = stackalloc BindGroupLayoutEntry[4];
        var texture = new TextureBindingLayout { SampleType = TextureSampleType.Float, ViewDimension = TextureViewDimension.Dimension2D };
        entries[0] = new BindGroupLayoutEntry { Binding = 0, Visibility = ShaderStage.Fragment, Texture = texture };
        entries[1] = new BindGroupLayoutEntry { Binding = 1, Visibility = ShaderStage.Fragment, Sampler = new SamplerBindingLayout { Type = SamplerBindingType.Filtering } };
        entries[2] = new BindGroupLayoutEntry { Binding = 2, Visibility = ShaderStage.Fragment, Buffer = new BufferBindingLayout { Type = BufferBindingType.Uniform } };
        entries[3] = new BindGroupLayoutEntry { Binding = 3, Visibility = ShaderStage.Fragment, Texture = texture };
        var layoutDescriptor = new BindGroupLayoutDescriptor { EntryCount = 4, Entries = entries };
        _postLayout = _api.DeviceCreateBindGroupLayout(_device.Device, &layoutDescriptor);
        BindGroupLayout* layout = _postLayout;
        var pipelineLayout = new PipelineLayoutDescriptor { BindGroupLayoutCount = 1, BindGroupLayouts = &layout };
        _postPipelineLayout = _api.DeviceCreatePipelineLayout(_device.Device, &pipelineLayout);

        var samplerDescriptor = new SamplerDescriptor
        {
            AddressModeU = AddressMode.ClampToEdge,
            AddressModeV = AddressMode.ClampToEdge,
            AddressModeW = AddressMode.ClampToEdge,
            MagFilter = FilterMode.Linear,
            MinFilter = FilterMode.Linear,
            MipmapFilter = MipmapFilterMode.Nearest,
            MaxAnisotropy = 1,
        };
        _clampSampler = _api.DeviceCreateSampler(_device.Device, &samplerDescriptor);
        _bright = CreatePostPipeline("fs_bright", TextureFormat.Rgba16float, additive: false);
        _down = CreatePostPipeline("fs_down", TextureFormat.Rgba16float, additive: false);
        _up = CreatePostPipeline("fs_up", TextureFormat.Rgba16float, additive: true);
    }

    private RenderPipeline* CompositeFor(TextureFormat format)
    {
        if (!_composite.TryGetValue(format, out Pointer<RenderPipeline> pipeline))
        {
            pipeline = new Pointer<RenderPipeline>(CreatePostPipeline("fs_composite", format, additive: false));
            _composite[format] = pipeline;
        }

        return pipeline.Value;
    }

    private RenderPipeline* CreatePostPipeline(string fragmentEntry, TextureFormat format, bool additive)
    {
        nint vs = Marshal.StringToCoTaskMemUTF8("vs_full"), fs = Marshal.StringToCoTaskMemUTF8(fragmentEntry);
        try
        {
            var add = new BlendState
            {
                Color = new BlendComponent { Operation = BlendOperation.Add, SrcFactor = BlendFactor.One, DstFactor = BlendFactor.One },
                Alpha = new BlendComponent { Operation = BlendOperation.Add, SrcFactor = BlendFactor.One, DstFactor = BlendFactor.Zero },
            };
            var target = new ColorTargetState { Format = format, Blend = additive ? &add : null, WriteMask = ColorWriteMask.All };
            var fragment = new FragmentState { Module = _postShader, EntryPoint = (byte*)fs, TargetCount = 1, Targets = &target };
            var descriptor = new RenderPipelineDescriptor
            {
                Layout = _postPipelineLayout,
                Vertex = new VertexState { Module = _postShader, EntryPoint = (byte*)vs },
                Primitive = new PrimitiveState { Topology = PrimitiveTopology.TriangleList, FrontFace = FrontFace.Ccw, CullMode = CullMode.None },
                Multisample = new MultisampleState { Count = 1, Mask = uint.MaxValue },
                Fragment = &fragment,
            };
            return _api.DeviceCreateRenderPipeline(_device.Device, &descriptor);
        }
        finally
        {
            Marshal.FreeCoTaskMem(vs);
            Marshal.FreeCoTaskMem(fs);
        }
    }

    /// <summary>Bright pass, down the chain, back up, and the scene with its glow into <paramref name="target"/>.</summary>
    private int EncodeBloom(CommandEncoder* encoder, TextureView* target, TextureFormat format)
    {
        BloomTargets bloom = _bloom!;
        Pass(bloom.Levels[0].View, _bright, bloom.Groups[0], LoadOp.Clear);
        for (int i = 1; i < BloomLevels; i++)
        {
            Pass(bloom.Levels[i].View, _down, bloom.Groups[i], LoadOp.Clear);
        }

        for (int i = BloomLevels - 2; i >= 0; i--)
        {
            Pass(bloom.Levels[i].View, _up, bloom.Groups[BloomLevels + i], LoadOp.Load);
        }

        Pass(target, CompositeFor(format), bloom.Groups[^1], LoadOp.Clear);
        return (2 * BloomLevels) + 1;

        void Pass(TextureView* view, RenderPipeline* pipeline, BindGroup* group, LoadOp load)
        {
            var color = new RenderPassColorAttachment
            {
                View = view,
                DepthSlice = uint.MaxValue,
                LoadOp = load,
                StoreOp = StoreOp.Store,
                ClearValue = new Color(0, 0, 0, 1),
            };
            var descriptor = new RenderPassDescriptor { ColorAttachmentCount = 1, ColorAttachments = &color };
            RenderPassEncoder* pass = _api.CommandEncoderBeginRenderPass(encoder, &descriptor);
            _api.RenderPassEncoderSetPipeline(pass, pipeline);
            _api.RenderPassEncoderSetBindGroup(pass, 0, group, 0, null);
            _api.RenderPassEncoderDraw(pass, 3, 1, 0, 0);
            _api.RenderPassEncoderEnd(pass);
            _api.RenderPassEncoderRelease(pass);
        }
    }

    private void DisposeBloom()
    {
        _bloom?.Dispose();
        _bloom = null;
        if (_postShader is null)
        {
            return;
        }

        foreach (Pointer<RenderPipeline> pipeline in _composite.Values)
        {
            _api.RenderPipelineRelease(pipeline.Value);
        }

        _api.RenderPipelineRelease(_bright);
        _api.RenderPipelineRelease(_down);
        _api.RenderPipelineRelease(_up);
        _api.SamplerRelease(_clampSampler);
        _api.PipelineLayoutRelease(_postPipelineLayout);
        _api.BindGroupLayoutRelease(_postLayout);
        _api.ShaderModuleRelease(_postShader);
    }

    private static string ReadShaderSource(string name)
    {
        using Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"Angel9.Render.{name}.wgsl")
            ?? throw new InvalidOperationException($"The shader {name} is missing from the assembly.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>One image of the bloom chain.</summary>
    private struct BloomLevel
    {
        public Texture* Texture;
        public TextureView* View;
        public int Width;
        public int Height;
    }

    /// <summary>The shader's <c>Post</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct PostUniform
    {
        public Vector4 Params;
        public Vector4 Flags;
    }

    /// <summary>The scene's image, the chain of bloom images, and the bind group of every pass.</summary>
    private sealed class BloomTargets : IDisposable
    {
        private readonly SceneRenderer _owner;
        private readonly List<nint> _buffers = [];

        public BloomTargets(SceneRenderer owner, TextureFormat format, int width, int height)
        {
            _owner = owner;
            Format = format;
            Width = width;
            Height = height;
            Scene = Create(format, width, height, out TextureView* sceneView);
            SceneView = sceneView;
            Levels = new BloomLevel[BloomLevels];
            for (int i = 0; i < BloomLevels; i++)
            {
                int w = Math.Max(1, width >> (i + 1)), h = Math.Max(1, height >> (i + 1));
                Texture* texture = Create(TextureFormat.Rgba16float, w, h, out TextureView* view);
                Levels[i] = new BloomLevel { Texture = texture, View = view, Width = w, Height = h };
            }

            // Bright pass from the scene; down passes from the level above; up passes from the level
            // below; the composite from the scene and the first level.
            float decode = IsSrgbTarget(format) ? 0 : 1;
            var groups = new List<nint>
            {
                Group(SceneView, null, 1f / width, 1f / height, decode),
            };
            for (int i = 1; i < BloomLevels; i++)
            {
                groups.Add(Group(Levels[i - 1].View, null, 0.5f / Levels[i - 1].Width, 0.5f / Levels[i - 1].Height, 0));
            }

            for (int i = 0; i < BloomLevels - 1; i++)
            {
                groups.Add(Group(Levels[i + 1].View, null, 0.5f / Levels[i + 1].Width, 0.5f / Levels[i + 1].Height, 0));
            }

            groups.Add(Group(SceneView, Levels[0].View, 1f / width, 1f / height, decode));
            Groups = new BindGroup*[groups.Count];
            for (int i = 0; i < groups.Count; i++)
            {
                Groups[i] = (BindGroup*)groups[i];
            }
        }

        public TextureFormat Format { get; }

        public int Width { get; }

        public int Height { get; }

        public Texture* Scene { get; }

        public TextureView* SceneView { get; }

        public BloomLevel[] Levels { get; }

        /// <summary>Bright, the down passes (1…), the up passes (into 0…), then the composite.</summary>
        public BindGroup*[] Groups { get; }

        public bool Fits(TextureFormat format, int width, int height) => Format == format && Width == width && Height == height;

        public void Dispose()
        {
            WebGPU api = _owner._api;
            foreach (BindGroup* group in Groups)
            {
                api.BindGroupRelease(group);
            }

            foreach (nint buffer in _buffers)
            {
                Rendering.Gpu.Release(_owner._device, (Buffer*)buffer);
            }

            Release(Scene, SceneView);
            foreach (BloomLevel level in Levels)
            {
                Release(level.Texture, level.View);
            }

            void Release(Texture* texture, TextureView* view)
            {
                api.TextureViewRelease(view);
                api.TextureDestroy(texture);
                api.TextureRelease(texture);
            }
        }

        private Texture* Create(TextureFormat format, int width, int height, out TextureView* view)
        {
            var descriptor = new TextureDescriptor
            {
                Usage = TextureUsage.RenderAttachment | TextureUsage.TextureBinding,
                Dimension = TextureDimension.Dimension2D,
                Size = new Extent3D((uint)width, (uint)height, 1),
                Format = format,
                MipLevelCount = 1,
                SampleCount = 1,
            };
            Texture* texture = _owner._api.DeviceCreateTexture(_owner._device.Device, &descriptor);
            view = _owner._api.TextureCreateView(texture, null);
            return texture;
        }

        private nint Group(TextureView* source, TextureView* glow, float texelX, float texelY, float decode)
        {
            var values = new PostUniform
            {
                Params = new Vector4(texelX, texelY, BloomThreshold, BloomStrength),
                Flags = new Vector4(decode, 0, 0, 0),
            };
            Buffer* buffer = Rendering.Gpu.CreateBuffer(_owner._device, BufferUsage.Uniform | BufferUsage.CopyDst, (ulong)sizeof(PostUniform), "bloom");
            _owner._api.QueueWriteBuffer(_owner._device.Queue, buffer, 0, &values, (nuint)sizeof(PostUniform));
            _buffers.Add((nint)buffer);

            BindGroupEntry* entries = stackalloc BindGroupEntry[4];
            entries[0] = new BindGroupEntry { Binding = 0, TextureView = source };
            entries[1] = new BindGroupEntry { Binding = 1, Sampler = _owner._clampSampler };
            entries[2] = new BindGroupEntry { Binding = 2, Buffer = buffer, Size = (ulong)sizeof(PostUniform) };
            entries[3] = new BindGroupEntry { Binding = 3, TextureView = glow is null ? source : glow };
            var descriptor = new BindGroupDescriptor { Layout = _owner._postLayout, EntryCount = 4, Entries = entries };
            return (nint)_owner._api.DeviceCreateBindGroup(_owner._device.Device, &descriptor);
        }
    }
}

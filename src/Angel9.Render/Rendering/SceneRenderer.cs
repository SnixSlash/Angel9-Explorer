using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Angel9.Render.Gpu;
using Angel9.Render.Scene;
using Silk.NET.WebGPU;
using Silk.NET.WebGPU.Extensions.WGPU;
using Buffer = Silk.NET.WebGPU.Buffer;

namespace Angel9.Render.Rendering;

/// <summary>
/// Draws a <see cref="RenderScene"/> with WebGPU: culls and picks levels on the CPU, then draws
/// each archetype's visible instances per level and part in one instanced call: opaque parts
/// first, then cut-outs (alpha to coverage), then decals and blended parts. Archetype content
/// and textures load in the background as instances come into view, upload within a time
/// budget per frame, and are evicted least-recently-drawn first beyond the memory budget.
/// Use from one thread (the view's render thread).
/// </summary>
public sealed unsafe partial class SceneRenderer : IDisposable
{
    private const ulong WholeSize = ulong.MaxValue;
    private const uint DepthSliceUndefined = uint.MaxValue;

    /// <summary>Textures one scene can have on the GPU at once with binding arrays; beyond it, materials show untextured.</summary>
    private const int TableTextures = 8192;

    /// <summary>Materials one scene can have with binding arrays; beyond it, parts take the default material.</summary>
    private const int TableMaterials = 131072;
    private const long TextureUploadBytesPerFrame = 48L << 20;
    private const int PickRowBytes = 256;

    /// <summary>Requests not repeated for this many frames are dropped from the loading queue.</summary>
    private const int RequestLifetimeFrames = 90;

    private static readonly Vector3 ModelBackground = new(30 / 255f, 30 / 255f, 30 / 255f);
    private static readonly Vector3 HighlightColor = new(1.0f, 0.55f, 0.05f);

    private readonly GpuDevice _device;
    private readonly WebGPU _api;
    private readonly Dictionary<(TextureFormat, int), Pipelines> _pipelines = [];
    private readonly CullResult _cull = new();
    private readonly List<(int Key, ArchetypeContent? Data, Exception? Error)> _loadedArchetypes = [];
    private readonly List<(object Key, PreparedTexture? Data, Exception? Error)> _loadedTextures = [];
    private readonly List<DrawItem>[] _passes = [[], [], [], [], []];
    private readonly BindGroupLayout* _frameLayout;
    private readonly BindGroupLayout* _materialLayout;
    private readonly PipelineLayout* _meshLayout;
    private readonly PipelineLayout* _frameOnlyLayout;
    private readonly ShaderModule* _shader;
    private readonly Sampler* _sampler;
    private readonly GpuTexture _white;
    private readonly GpuTexture _flatNormal;
    private readonly Buffer* _frameUniform;

    /// <summary>Every texture in one binding array and every material in one table (see <see cref="GpuDevice.BindlessTextures"/>).</summary>
    private readonly bool _bindless;

    /// <summary>Slots in the texture binding array.</summary>
    private readonly int _tableSize;

    private SceneState? _state;
    private GpuTargets? _targets;
    private bool _skyDrawn;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private SkyLight? _sky;
    private float _skyHours;
    private GameSky? _skySource;
    private PickTargets? _pickTargets;
    private RenderPipeline* _pickOpaque;
    private RenderPipeline* _pickCutout;
    private long _frame;

    public SceneRenderer(GpuDevice device)
    {
        _device = device;
        _api = device.Api;
        _bindless = device.SupportsBindless;
        _tableSize = _bindless ? Math.Min(device.BindlessTextures, TableTextures) : 0;
        _shader = CreateShader();
        _frameLayout = CreateFrameLayout();
        _materialLayout = CreateMaterialLayout();
        CreateShadowResources();
        BindGroupLayout** layouts = stackalloc BindGroupLayout*[3] { _frameLayout, _materialLayout, _shadowSampleLayout };
        var meshLayout = new PipelineLayoutDescriptor { BindGroupLayoutCount = 3, BindGroupLayouts = layouts };
        _meshLayout = _api.DeviceCreatePipelineLayout(device.Device, &meshLayout);
        var frameOnly = new PipelineLayoutDescriptor { BindGroupLayoutCount = 1, BindGroupLayouts = layouts };
        _frameOnlyLayout = _api.DeviceCreatePipelineLayout(device.Device, &frameOnly);
        var sampler = new SamplerDescriptor
        {
            AddressModeU = AddressMode.Repeat,
            AddressModeV = AddressMode.Repeat,
            AddressModeW = AddressMode.Repeat,
            MagFilter = FilterMode.Linear,
            MinFilter = FilterMode.Linear,
            MipmapFilter = MipmapFilterMode.Linear,
            LodMinClamp = 0,
            LodMaxClamp = 32,
            MaxAnisotropy = 8,
        };
        _sampler = _api.DeviceCreateSampler(device.Device, &sampler);
        _white = GpuTexture.Upload(device, new PreparedTexture("white", GpuFormat.Rgba8, 1, 1, [[255, 255, 255, 255]], true));
        _flatNormal = GpuTexture.Upload(device, new PreparedTexture("flat normal", GpuFormat.Rgba8, 1, 1, [[128, 128, 255, 255]], true));
        _frameUniform = Rendering.Gpu.CreateBuffer(device, BufferUsage.Uniform | BufferUsage.CopyDst, (ulong)sizeof(FrameUniform), "frame");
    }

    /// <summary>Raised from a loader thread when something finished loading, so the view can draw again.</summary>
    public event Action? ContentArrived;

    public RenderScene? Scene => _state?.Scene;

    /// <summary>Problems met while loading content (most recent last), for the view's notes.</summary>
    public IReadOnlyList<string> Problems => _state?.Problems.ToArray() ?? [];

    /// <summary>Shows another scene; the old one's GPU data is released.</summary>
    public void SetScene(RenderScene? scene)
    {
        if (ReferenceEquals(scene, _state?.Scene))
        {
            return;
        }

        Array.Clear(_fitted);
        _state?.Dispose();
        _state = scene is null ? null : new SceneState(this, scene);
    }

    /// <summary>Draws one frame into <paramref name="target"/> (a texture view of <paramref name="format"/>).</summary>
    public FrameStats Render(TextureView* target, TextureFormat format, int width, int height, in CameraView view, RenderSettings settings)
    {
        _frame++;
        int samples = settings.Samples > 1 ? 4 : 1;
        if (_targets is null || !_targets.Fits(format, width, height, samples))
        {
            _targets?.Dispose();
            _targets = new GpuTargets(_device, format, width, height, samples);
        }

        Pipelines pipelines = PipelinesFor(format, samples);
        SceneState? state = _state;
        int draws = 0, instances = 0;
        long triangles = 0;
        long started = Stopwatch.GetTimestamp();
        state?.Prepare(view, settings, _frame, height);
        double prepare = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        started = Stopwatch.GetTimestamp();
        bool encode = !IsSrgbTarget(format);
        bool sun = settings.Lighting == SceneLighting.Sun;
        SkyLight sky = SkyAt(settings.Hours, settings.GameSky);

        // With the sun, the sky pass covers the background; the clear colour only shows without a scene.
        Vector3 background = sun ? LinearToSrgb(ToneMap(sky.Horizon * sky.Exposure)) : ModelBackground;
        state?.UpdateLamps(view.Eye, (int)MathF.Floor(sky.Hours) % 24, settings.LampLight && sun && sky.Night > 0.01f);
        WriteFrameUniform(view, settings, state, encode, sky);
        PrepareShadows(state, view, settings, sky);
        if (state is not null && _cull.VisibleCount > 0)
        {
            SortIntoPasses(state);
        }

        CommandEncoder* encoder = _api.DeviceCreateCommandEncoder(_device.Device, null);
        if (state is not null)
        {
            draws += EncodeShadows(encoder, state);
        }

        // With bloom the frame is drawn into its own image first, and reaches the target through the bloom passes.
        bool bloom = settings.Bloom && sun && state is not null;
        if (bloom)
        {
            EnsureBloom(format, width, height);
        }

        TextureView* drawn = bloom ? BloomSceneView : target;
        Vector3 clear = encode ? background : SrgbToLinear(background);
        var color = new RenderPassColorAttachment
        {
            View = samples > 1 ? _targets.ColorView.Value : drawn,
            ResolveTarget = samples > 1 ? drawn : null,
            DepthSlice = DepthSliceUndefined,
            LoadOp = LoadOp.Clear,
            StoreOp = samples > 1 ? StoreOp.Discard : StoreOp.Store,
            ClearValue = new Color(clear.X, clear.Y, clear.Z, 1),
        };
        var depth = new RenderPassDepthStencilAttachment
        {
            View = _targets.DepthView.Value,
            DepthLoadOp = LoadOp.Clear,
            DepthStoreOp = StoreOp.Discard,
            DepthClearValue = 0,
        };
        var passDescriptor = new RenderPassDescriptor { ColorAttachmentCount = 1, ColorAttachments = &color, DepthStencilAttachment = &depth };
        RenderPassEncoder* pass = _api.CommandEncoderBeginRenderPass(encoder, &passDescriptor);
        _skyDrawn = false;

        if (state is { FrameGroup: not null } && _cull.VisibleCount > 0 && (!_bindless || state.TableGroup is not null))
        {
            _api.RenderPassEncoderSetBindGroup(pass, 0, state.FrameGroup, 0, null);
            if (_bindless)
            {
                _api.RenderPassEncoderSetBindGroup(pass, 1, state.TableGroup, 0, null);
            }

            _api.RenderPassEncoderSetBindGroup(pass, 2, ShadowSampleGroup, 0, null);

            // Opaque, then cut-outs, then the sky where neither drew, then decals onto them, then
            // what blends over everything.
            foreach (MaterialAlpha alpha in (ReadOnlySpan<MaterialAlpha>)[MaterialAlpha.Opaque, MaterialAlpha.Cutout, MaterialAlpha.Decal, MaterialAlpha.Water, MaterialAlpha.Blend])
            {
                if (alpha == MaterialAlpha.Decal && sun)
                {
                    draws += DrawSky(pass, pipelines, state);
                }

                List<DrawItem> items = _passes[(int)alpha];
                if (items.Count > 0)
                {
                    _api.RenderPassEncoderSetPipeline(pass, alpha switch
                    {
                        MaterialAlpha.Cutout => pipelines.Cutout,
                        MaterialAlpha.Decal => pipelines.Decal,
                        MaterialAlpha.Blend => pipelines.Blend,
                        MaterialAlpha.Water => pipelines.Water,
                        _ => pipelines.Mesh,
                    });
                    draws += DrawItems(pass, items, edges: false);
                }
            }

            foreach (DrawRange range in _cull.Ranges)
            {
                instances += range.Count;
                triangles += (long)state.ResidentAt(range.Archetype).Mesh.Lods[range.Lod].TriangleCount * range.Count;
            }

            if (settings.Wireframe)
            {
                _api.RenderPassEncoderSetPipeline(pass, pipelines.Wire);
                Resident? bound = null;
                foreach (List<DrawItem> items in _passes)
                {
                    foreach (DrawItem item in items)
                    {
                        if (item.Part.EdgeIndexCount == 0)
                        {
                            continue;
                        }

                        if (!ReferenceEquals(bound, item.Resident))
                        {
                            _api.RenderPassEncoderSetVertexBuffer(pass, 0, item.Resident.Mesh.Vertices, 0, WholeSize);
                            _api.RenderPassEncoderSetIndexBuffer(pass, item.Resident.Mesh.Edges, IndexFormat.Uint32, 0, WholeSize);
                            bound = item.Resident;
                        }

                        _api.RenderPassEncoderDrawIndexed(pass, (uint)item.Part.EdgeIndexCount, (uint)item.Range.Count, (uint)item.Part.FirstEdge, item.Part.BaseVertex, (uint)item.First);
                        draws++;
                    }
                }
            }
        }

        if (sun && !_skyDrawn && state is { FrameGroup: not null })
        {
            // Nothing in view: only the sky.
            draws += DrawSky(pass, pipelines, state);
        }

        if (state is { FrameGroup: not null } && sun)
        {
            draws += DrawGlows(pass, pipelines, state, settings, sky);
        }

        if (settings.Grid && state is { FrameGroup: not null })
        {
            _api.RenderPassEncoderSetPipeline(pass, pipelines.Grid);
            _api.RenderPassEncoderSetBindGroup(pass, 0, state.FrameGroup, 0, null);
            _api.RenderPassEncoderDraw(pass, 6, 1, 0, 0);
            draws++;
        }

        if (state is { FrameGroup: not null, LineCount: > 0 })
        {
            _api.RenderPassEncoderSetPipeline(pass, pipelines.Line);
            _api.RenderPassEncoderSetBindGroup(pass, 0, state.FrameGroup, 0, null);
            _api.RenderPassEncoderSetVertexBuffer(pass, 0, state.LineBuffer, 0, WholeSize);
            _api.RenderPassEncoderDraw(pass, (uint)state.LineCount, 1, 0, 0);
            draws++;
        }

        _api.RenderPassEncoderEnd(pass);
        _api.RenderPassEncoderRelease(pass);
        if (bloom)
        {
            draws += EncodeBloom(encoder, target, format);
        }

        double encoding = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        CommandBuffer* commands = _api.CommandEncoderFinish(encoder, null);
        _api.QueueSubmit(_device.Queue, 1, &commands);
        _api.CommandBufferRelease(commands);
        _api.CommandEncoderRelease(encoder);

        return new FrameStats(0, 0, draws, instances, triangles, state?.GpuBytes ?? 0, state?.ResidentCount ?? 0, state?.Loading ?? 0, width, height, _device.Info.ToString(), state?.ProblemCount ?? 0, state?.LastProblem)
        {
            PrepareMilliseconds = prepare,
            EncodeMilliseconds = encoding,
        };
    }

    /// <summary>
    /// Finds what the last frame drew at a pixel (top-left origin), by drawing instance numbers
    /// and distances for that pixel. Call right after <see cref="Render"/> for the same view;
    /// blocks until the GPU answers (a few milliseconds). Null where only background shows.
    /// </summary>
    public PickResult? Pick(int x, int y, int width, int height, in CameraView view, RenderSettings settings)
    {
        if (_state is not { FrameGroup: not null, Snapshot: { } snapshot } state || _cull.VisibleCount == 0 || x < 0 || y < 0 || x >= width || y >= height
            || (_bindless && state.TableGroup is null))
        {
            return null;
        }

        if (_pickTargets is null || !_pickTargets.Fits(width, height))
        {
            _pickTargets?.Dispose();
            _pickTargets = new PickTargets(_device, width, height);
        }

        // The draws are this frame's, as Render sorted them.
        EnsurePickPipelines();
        CommandEncoder* encoder = _api.DeviceCreateCommandEncoder(_device.Device, null);
        RenderPassColorAttachment* colors = stackalloc RenderPassColorAttachment[2];
        colors[0] = new RenderPassColorAttachment { View = _pickTargets.IdView, DepthSlice = DepthSliceUndefined, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Store, ClearValue = new Color(0, 0, 0, 0) };
        colors[1] = new RenderPassColorAttachment { View = _pickTargets.DistanceView, DepthSlice = DepthSliceUndefined, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Store, ClearValue = new Color(0, 0, 0, 0) };
        var depth = new RenderPassDepthStencilAttachment
        {
            View = _pickTargets.DepthView,
            DepthLoadOp = LoadOp.Clear,
            DepthStoreOp = StoreOp.Discard,
            DepthClearValue = 0,
        };
        var passDescriptor = new RenderPassDescriptor { ColorAttachmentCount = 2, ColorAttachments = colors, DepthStencilAttachment = &depth };
        RenderPassEncoder* pass = _api.CommandEncoderBeginRenderPass(encoder, &passDescriptor);
        _api.RenderPassEncoderSetScissorRect(pass, (uint)x, (uint)y, 1, 1);
        _api.RenderPassEncoderSetBindGroup(pass, 0, state.FrameGroup, 0, null);
        if (_bindless)
        {
            _api.RenderPassEncoderSetBindGroup(pass, 1, state.TableGroup, 0, null);
        }

        _api.RenderPassEncoderSetBindGroup(pass, 2, ShadowSampleGroup, 0, null);
        _api.RenderPassEncoderSetPipeline(pass, _pickOpaque);
        DrawItems(pass, _passes[(int)MaterialAlpha.Opaque], edges: false);
        DrawItems(pass, _passes[(int)MaterialAlpha.Blend], edges: false);
        DrawItems(pass, _passes[(int)MaterialAlpha.Decal], edges: false);
        DrawItems(pass, _passes[(int)MaterialAlpha.Water], edges: false);
        _api.RenderPassEncoderSetPipeline(pass, _pickCutout);
        DrawItems(pass, _passes[(int)MaterialAlpha.Cutout], edges: false);
        _api.RenderPassEncoderEnd(pass);
        _api.RenderPassEncoderRelease(pass);

        var extent = new Extent3D(1, 1, 1);
        var idSource = new ImageCopyTexture { Texture = _pickTargets.Id, Origin = new Origin3D((uint)x, (uint)y, 0), Aspect = TextureAspect.All };
        var idDestination = new ImageCopyBuffer { Buffer = _pickTargets.Readback, Layout = new TextureDataLayout { Offset = 0, BytesPerRow = PickRowBytes, RowsPerImage = 1 } };
        _api.CommandEncoderCopyTextureToBuffer(encoder, &idSource, &idDestination, &extent);
        var distanceSource = new ImageCopyTexture { Texture = _pickTargets.Distance, Origin = new Origin3D((uint)x, (uint)y, 0), Aspect = TextureAspect.All };
        var distanceDestination = new ImageCopyBuffer { Buffer = _pickTargets.Readback, Layout = new TextureDataLayout { Offset = PickRowBytes, BytesPerRow = PickRowBytes, RowsPerImage = 1 } };
        _api.CommandEncoderCopyTextureToBuffer(encoder, &distanceSource, &distanceDestination, &extent);
        CommandBuffer* commands = _api.CommandEncoderFinish(encoder, null);
        _api.QueueSubmit(_device.Queue, 1, &commands);
        _api.CommandBufferRelease(commands);
        _api.CommandEncoderRelease(encoder);

        byte[] bytes = ReadBack(_pickTargets.Readback, 2 * PickRowBytes);
        uint id = BitConverter.ToUInt32(bytes, 0);
        float distance = BitConverter.ToSingle(bytes, PickRowBytes);
        if (id == 0 || id - 1 >= (uint)snapshot.Instances.Length)
        {
            return null;
        }

        // The ray through the pixel's centre, from the inverse of the view-projection.
        Vector3 direction = view.Forward;
        if (Matrix4x4.Invert(view.ViewProjection, out Matrix4x4 inverse))
        {
            float ndcX = (((x + 0.5f) / width) * 2) - 1, ndcY = 1 - (((y + 0.5f) / height) * 2);
            var far = Vector4.Transform(new Vector4(ndcX, ndcY, 0.5f, 1), inverse);
            if (far.W != 0)
            {
                direction = Vector3.Normalize((new Vector3(far.X, far.Y, far.Z) / far.W) - view.Eye);
            }
        }

        return new PickResult(snapshot, (int)(id - 1), distance, view.Eye + (direction * distance));
    }

    /// <summary>
    /// Draws one frame off screen and reads it back as RGBA rows (for tests and screenshots).
    /// Blocks until the GPU is done.
    /// </summary>
    public byte[] RenderToImage(int width, int height, in CameraView view, RenderSettings settings, out FrameStats stats)
    {
        var descriptor = new TextureDescriptor
        {
            Usage = TextureUsage.RenderAttachment | TextureUsage.CopySrc,
            Dimension = TextureDimension.Dimension2D,
            Size = new Extent3D((uint)width, (uint)height, 1),
            Format = TextureFormat.Rgba8Unorm,
            MipLevelCount = 1,
            SampleCount = 1,
        };
        Texture* texture = _api.DeviceCreateTexture(_device.Device, &descriptor);
        TextureView* textureView = _api.TextureCreateView(texture, null);
        uint rowBytes = (uint)((width * 4) + 255) & ~255u;
        Buffer* readback = Rendering.Gpu.CreateBuffer(_device, BufferUsage.MapRead | BufferUsage.CopyDst, (ulong)rowBytes * (ulong)height, "readback");
        try
        {
            stats = Render(textureView, TextureFormat.Rgba8Unorm, width, height, view, settings);
            CommandEncoder* encoder = _api.DeviceCreateCommandEncoder(_device.Device, null);
            var source = new ImageCopyTexture { Texture = texture, Aspect = TextureAspect.All };
            var destination = new ImageCopyBuffer { Buffer = readback, Layout = new TextureDataLayout { BytesPerRow = rowBytes, RowsPerImage = (uint)height } };
            var extent = new Extent3D((uint)width, (uint)height, 1);
            _api.CommandEncoderCopyTextureToBuffer(encoder, &source, &destination, &extent);
            CommandBuffer* commands = _api.CommandEncoderFinish(encoder, null);
            _api.QueueSubmit(_device.Queue, 1, &commands);
            _api.CommandBufferRelease(commands);
            _api.CommandEncoderRelease(encoder);

            byte[] mapped = ReadBack(readback, (int)(rowBytes * height));
            byte[] rgba = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
            {
                mapped.AsSpan((int)(y * rowBytes), width * 4).CopyTo(rgba.AsSpan(y * width * 4));
            }

            return rgba;
        }
        finally
        {
            Rendering.Gpu.Release(_device, readback);
            _api.TextureViewRelease(textureView);
            _api.TextureDestroy(texture);
            _api.TextureRelease(texture);
        }
    }

    /// <summary>Waits for every queued load to finish and uploads it (tests and screenshots want a complete frame).</summary>
    public void FinishLoading(in CameraView view, RenderSettings settings, TimeSpan timeout)
    {
        if (_state is not { } state)
        {
            return;
        }

        DateTime end = DateTime.UtcNow + timeout;
        do
        {
            _frame++;
            state.Prepare(view, settings with { UploadMilliseconds = 1000 }, _frame, 1080);
            if (state.Loading == 0)
            {
                return;
            }

            Thread.Sleep(5);
        }
        while (DateTime.UtcNow < end);
    }

    public void Dispose()
    {
        _state?.Dispose();
        _state = null;
        _targets?.Dispose();
        _pickTargets?.Dispose();
        foreach (Pipelines pipelines in _pipelines.Values)
        {
            _api.RenderPipelineRelease(pipelines.Mesh);
            _api.RenderPipelineRelease(pipelines.Cutout);
            _api.RenderPipelineRelease(pipelines.Blend);
            _api.RenderPipelineRelease(pipelines.Decal);
            _api.RenderPipelineRelease(pipelines.Wire);
            _api.RenderPipelineRelease(pipelines.Grid);
            if (pipelines.Line is not null)
            {
                _api.RenderPipelineRelease(pipelines.Line);
            }

            if (pipelines.Sky is not null)
            {
                _api.RenderPipelineRelease(pipelines.Sky);
            }

            foreach (Pointer<RenderPipeline> extra in (ReadOnlySpan<Pointer<RenderPipeline>>)[pipelines.WaterPointer, pipelines.GlowPointer, pipelines.MarkerPointer])
            {
                if (extra.Value is not null)
                {
                    _api.RenderPipelineRelease(extra.Value);
                }
            }
        }

        if (_pickOpaque is not null)
        {
            _api.RenderPipelineRelease(_pickOpaque);
            _api.RenderPipelineRelease(_pickCutout);
        }

        _white.Dispose();
        _flatNormal.Dispose();
        Rendering.Gpu.Release(_device, _frameUniform);
        _api.SamplerRelease(_sampler);
        _api.PipelineLayoutRelease(_meshLayout);
        _api.PipelineLayoutRelease(_frameOnlyLayout);
        _api.BindGroupLayoutRelease(_frameLayout);
        _api.BindGroupLayoutRelease(_materialLayout);
        DisposeShadows();
        DisposeBloom();
        _api.ShaderModuleRelease(_shader);
    }

    private static bool IsSrgbTarget(TextureFormat format) => format is TextureFormat.Bgra8UnormSrgb or TextureFormat.Rgba8UnormSrgb;

    private static Vector3 SrgbToLinear(Vector3 c) => new(SrgbToLinear(c.X), SrgbToLinear(c.Y), SrgbToLinear(c.Z));

    private static float SrgbToLinear(float c) => c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);

    private static Vector3 LinearToSrgb(Vector3 c) => new(LinearToSrgb(c.X), LinearToSrgb(c.Y), LinearToSrgb(c.Z));

    private static float LinearToSrgb(float c)
    {
        c = Math.Clamp(c, 0, 1);
        return c <= 0.0031308f ? c * 12.92f : (1.055f * MathF.Pow(c, 1 / 2.4f)) - 0.055f;
    }

    /// <summary>The shader's tone curve, for the clear colour.</summary>
    private static Vector3 ToneMap(Vector3 x) =>
        Vector3.Clamp(x * ((2.51f * x) + new Vector3(0.03f)) / ((x * ((2.43f * x) + new Vector3(0.59f))) + new Vector3(0.14f)), Vector3.Zero, Vector3.One);

    /// <summary>The light for an hour, worked out again only when the hour changes.</summary>
    private SkyLight SkyAt(float hours, GameSky? game)
    {
        if (_sky is null || _skyHours != hours || _skySource != game)
        {
            _sky = game?.At(hours) ?? SkyModel.At(hours);
            _skySource = game;
            _skyHours = hours;
        }

        return _sky;
    }

    /// <summary>The sky over what has not been drawn (depth still cleared to the far plane).</summary>
    private int DrawSky(RenderPassEncoder* pass, Pipelines pipelines, SceneState? state)
    {
        if (_skyDrawn || state?.FrameGroup is null)
        {
            return 0;
        }

        _skyDrawn = true;
        _api.RenderPassEncoderSetPipeline(pass, pipelines.Sky);
        _api.RenderPassEncoderSetBindGroup(pass, 0, state.FrameGroup, 0, null);
        _api.RenderPassEncoderDraw(pass, 3, 1, 0, 0);
        return 1;
    }

    /// <summary>The scene's lights: glows when it is dark, markers when asked for. Returns the draws made.</summary>
    private int DrawGlows(RenderPassEncoder* pass, Pipelines pipelines, SceneState state, RenderSettings settings, SkyLight sky)
    {
        int draws = 0;
        bool glows = settings.LightGlows && sky.Night > 0.01f;
        foreach ((bool on, Pointer<RenderPipeline> pipeline) in (ReadOnlySpan<(bool, Pointer<RenderPipeline>)>)[(glows, pipelines.GlowPointer), (settings.LightMarkers, pipelines.MarkerPointer)])
        {
            if (!on)
            {
                continue;
            }

            foreach ((Pointer<Buffer> buffer, int count) in (ReadOnlySpan<(Pointer<Buffer>, int)>)[(new(state.FarGlowBuffer), state.FarGlowCount), (new(state.NearGlowBuffer), state.NearGlowCount)])
            {
                if (count == 0)
                {
                    continue;
                }

                _api.RenderPassEncoderSetPipeline(pass, pipeline.Value);
                _api.RenderPassEncoderSetBindGroup(pass, 0, state.FrameGroup, 0, null);
                _api.RenderPassEncoderSetVertexBuffer(pass, 0, buffer.Value, 0, WholeSize);
                _api.RenderPassEncoderDraw(pass, 6, (uint)count, 0, 0);
                draws++;
            }
        }

        return draws;
    }

    private void WriteFrameUniform(in CameraView view, RenderSettings settings, SceneState? state, bool encode, SkyLight sky)
    {
        bool sun = settings.Lighting == SceneLighting.Sun;
        int highlight = state?.Snapshot?.Highlight ?? -1;
        Matrix4x4.Invert(view.ViewProjection, out Matrix4x4 inverse);
        var uniform = new FrameUniform
        {
            ViewProjection = view.ViewProjection,
            InverseViewProjection = inverse,
            Eye = new Vector4(view.Eye, 1),
            Options = new Vector4(settings.Textured ? 1 : 0, settings.SmoothNormals ? 1 : 0, 2e-3f, encode ? 1 : 0),
            WireColor = new Vector4(0.06f, 0.06f, 0.07f, 1),
            Grid = state?.GridParameters ?? default,
            GridCenter = state?.GridCenter ?? default,
            Sun = new Vector4(sky.LightDirection, sun ? 1 : 0),
            Sky = new Vector4(sky.Zenith, sun ? settings.FogDensity : 0),
            Highlight = new Vector4(highlight + 1, SrgbToLinear(HighlightColor).X, SrgbToLinear(HighlightColor).Y, SrgbToLinear(HighlightColor).Z),
            Light = new Vector4(sky.LightColor, sky.Exposure),
            Horizon = new Vector4(sky.Horizon, sky.Night),
            Glow = new Vector4(sky.Glow, 0),
            AmbientUp = new Vector4(sky.AmbientUp, 0),
            AmbientDown = new Vector4(sky.AmbientDown, 0),
            SunSky = new Vector4(sky.SunDirection, 0),
            Moon = new Vector4(sky.MoonDirection, 0),
            Lamps = new Vector4(MathF.Floor(sky.Hours), sky.Night, view.PixelsPerUnitAtOne(Math.Max(1, _targets?.Height ?? 1080)), (float)_clock.Elapsed.TotalSeconds % 3600),
            CameraRight = new Vector4(view.View.M11, view.View.M21, view.View.M31, 0),
            CameraUp = new Vector4(view.View.M12, view.View.M22, view.View.M32, 0),
            LampGridInfo = state?.LampGrid.Grid ?? default,
        };
        _api.QueueWriteBuffer(_device.Queue, _frameUniform, 0, &uniform, (nuint)sizeof(FrameUniform));
    }

    /// <summary>
    /// Splits this frame's draws by how their materials treat alpha. With binding arrays, each
    /// draw then gets its own run of (instance, material) entries in the visible buffer.
    /// </summary>
    private void SortIntoPasses(SceneState state)
    {
        foreach (List<DrawItem> list in _passes)
        {
            list.Clear();
        }

        foreach (DrawRange range in _cull.Ranges)
        {
            Resident resident = state.ResidentAt(range.Archetype);
            foreach (MeshPart part in resident.Mesh.Lods[range.Lod].Parts)
            {
                GpuMaterial material = resident.MaterialFor(part);
                _passes[(int)material.Desc.Alpha].Add(new DrawItem(resident, part, material, range, range.First));
            }
        }

        SortShadowPasses(state);
        if (_bindless)
        {
            var lists = new List<(List<DrawItem>, CullResult)>();
            lists.AddRange(_passes.Select(p => (p, _cull)));
            lists.AddRange(ShadowLists());
            state.UploadEntries(lists);
        }
    }

    private int DrawItems(RenderPassEncoder* pass, List<DrawItem> items, bool edges)
    {
        Resident? boundMesh = null;
        BindGroup* boundGroup = null;
        foreach (DrawItem item in items)
        {
            if (!ReferenceEquals(item.Resident, boundMesh))
            {
                _api.RenderPassEncoderSetVertexBuffer(pass, 0, item.Resident.Mesh.Vertices, 0, WholeSize);
                _api.RenderPassEncoderSetIndexBuffer(pass, edges ? item.Resident.Mesh.Edges : item.Resident.Mesh.Indices, IndexFormat.Uint32, 0, WholeSize);
                boundMesh = item.Resident;
            }

            if (!_bindless && item.Material.Group != boundGroup)
            {
                _api.RenderPassEncoderSetBindGroup(pass, 1, item.Material.Group, 0, null);
                boundGroup = item.Material.Group;
            }

            _api.RenderPassEncoderDrawIndexed(pass, (uint)item.Part.IndexCount, (uint)item.Range.Count, (uint)item.Part.FirstIndex, item.Part.BaseVertex, (uint)item.First);
        }

        return items.Count;
    }

    private byte[] ReadBack(Buffer* buffer, int length)
    {
        var status = BufferMapAsyncStatus.Unknown;
        int done = 0;
        var request = new MapRequest { Status = &status, Done = &done };
        _api.BufferMapAsync(buffer, MapMode.Read, 0, (nuint)length, new PfnBufferMapCallback(&OnMapped), &request);
        for (int spin = 0; spin < 1000 && Volatile.Read(ref done) == 0; spin++)
        {
            _device.Poll(wait: true);
        }

        if (status != BufferMapAsyncStatus.Success)
        {
            throw new InvalidOperationException($"Reading back from the GPU failed: {status}.");
        }

        byte* mapped = (byte*)_api.BufferGetConstMappedRange(buffer, 0, (nuint)length);
        byte[] copy = new ReadOnlySpan<byte>(mapped, length).ToArray();
        _api.BufferUnmap(buffer);
        return copy;
    }

    private struct MapRequest
    {
        public BufferMapAsyncStatus* Status;
        public int* Done;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnMapped(BufferMapAsyncStatus status, void* user)
    {
        var request = (MapRequest*)user;
        *request->Status = status;
        Volatile.Write(ref *request->Done, 1);
    }

    /// <summary>The scene shader with the bindings of the path in use put in.</summary>
    internal static string ShaderSource(bool bindless, int textures)
    {
        string body = ReadShader("Scene");
        string bindings = ReadShader(bindless ? "SceneBindingsBindless" : "SceneBindingsClassic").Replace("TEXTURE_COUNT", textures.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        return body.Replace("//#BINDINGS", bindings, StringComparison.Ordinal);

        static string ReadShader(string name)
        {
            using Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"Angel9.Render.{name}.wgsl")
                ?? throw new InvalidOperationException($"The shader {name} is missing from the assembly.");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
    }

    private ShaderModule* CreateShader()
    {
        nint code = Marshal.StringToCoTaskMemUTF8(ShaderSource(_bindless, _tableSize));
        try
        {
            var wgsl = new ShaderModuleWGSLDescriptor { Chain = new ChainedStruct { SType = SType.ShaderModuleWgslDescriptor }, Code = (byte*)code };
            var descriptor = new ShaderModuleDescriptor { NextInChain = (ChainedStruct*)&wgsl };
            return _api.DeviceCreateShaderModule(_device.Device, &descriptor);
        }
        finally
        {
            Marshal.FreeCoTaskMem(code);
        }
    }

    private BindGroupLayout* CreateFrameLayout()
    {
        BindGroupLayoutEntry* entries = stackalloc BindGroupLayoutEntry[6];
        entries[0] = new BindGroupLayoutEntry { Binding = 0, Visibility = ShaderStage.Vertex | ShaderStage.Fragment, Buffer = new BufferBindingLayout { Type = BufferBindingType.Uniform } };
        entries[1] = new BindGroupLayoutEntry { Binding = 1, Visibility = ShaderStage.Vertex, Buffer = new BufferBindingLayout { Type = BufferBindingType.ReadOnlyStorage } };
        entries[2] = new BindGroupLayoutEntry { Binding = 2, Visibility = ShaderStage.Vertex, Buffer = new BufferBindingLayout { Type = BufferBindingType.ReadOnlyStorage } };
        // The lamps that light surfaces: the lamps, the grid's cells and the lamp numbers they list.
        for (uint b = 3; b <= 5; b++)
        {
            entries[b] = new BindGroupLayoutEntry { Binding = b, Visibility = ShaderStage.Fragment, Buffer = new BufferBindingLayout { Type = BufferBindingType.ReadOnlyStorage } };
        }

        var descriptor = new BindGroupLayoutDescriptor { EntryCount = 6, Entries = entries };
        return _api.DeviceCreateBindGroupLayout(_device.Device, &descriptor);
    }

    private BindGroupLayout* CreateMaterialLayout()
    {
        if (_bindless)
        {
            // Every texture in one array, the sampler, and every material's values in one table.
            var count = new BindGroupLayoutEntryExtras { Chain = new ChainedStruct { SType = (SType)NativeSType.STypeBindGroupLayoutEntryExtras }, Count = (uint)_tableSize };
            BindGroupLayoutEntry* table = stackalloc BindGroupLayoutEntry[3];
            table[0] = new BindGroupLayoutEntry
            {
                NextInChain = (ChainedStruct*)&count,
                Binding = 0,
                Visibility = ShaderStage.Fragment,
                Texture = new TextureBindingLayout { SampleType = TextureSampleType.Float, ViewDimension = TextureViewDimension.Dimension2D },
            };
            table[1] = new BindGroupLayoutEntry { Binding = 1, Visibility = ShaderStage.Fragment, Sampler = new SamplerBindingLayout { Type = SamplerBindingType.Filtering } };
            table[2] = new BindGroupLayoutEntry { Binding = 2, Visibility = ShaderStage.Fragment, Buffer = new BufferBindingLayout { Type = BufferBindingType.ReadOnlyStorage } };
            var tableDescriptor = new BindGroupLayoutDescriptor { EntryCount = 3, Entries = table };
            return _api.DeviceCreateBindGroupLayout(_device.Device, &tableDescriptor);
        }

        BindGroupLayoutEntry* entries = stackalloc BindGroupLayoutEntry[4];
        var texture = new TextureBindingLayout { SampleType = TextureSampleType.Float, ViewDimension = TextureViewDimension.Dimension2D };
        entries[0] = new BindGroupLayoutEntry { Binding = 0, Visibility = ShaderStage.Fragment, Buffer = new BufferBindingLayout { Type = BufferBindingType.Uniform } };
        entries[1] = new BindGroupLayoutEntry { Binding = 1, Visibility = ShaderStage.Fragment, Texture = texture };
        entries[2] = new BindGroupLayoutEntry { Binding = 2, Visibility = ShaderStage.Fragment, Texture = texture };
        entries[3] = new BindGroupLayoutEntry { Binding = 3, Visibility = ShaderStage.Fragment, Sampler = new SamplerBindingLayout { Type = SamplerBindingType.Filtering } };
        var descriptor = new BindGroupLayoutDescriptor { EntryCount = 4, Entries = entries };
        return _api.DeviceCreateBindGroupLayout(_device.Device, &descriptor);
    }

    private static VertexBufferLayout MeshVertexLayout(VertexAttribute* attributes)
    {
        attributes[0] = new VertexAttribute { Format = VertexFormat.Float32x3, Offset = 0, ShaderLocation = 0 };
        attributes[1] = new VertexAttribute { Format = VertexFormat.Float32x3, Offset = 12, ShaderLocation = 1 };
        attributes[2] = new VertexAttribute { Format = VertexFormat.Float32x2, Offset = 24, ShaderLocation = 2 };
        attributes[3] = new VertexAttribute { Format = VertexFormat.Unorm8x4, Offset = 32, ShaderLocation = 3 };
        return new VertexBufferLayout { ArrayStride = MeshVertex.Size, StepMode = VertexStepMode.Vertex, AttributeCount = 4, Attributes = attributes };
    }

    private Pipelines PipelinesFor(TextureFormat format, int samples)
    {
        if (_pipelines.TryGetValue((format, samples), out Pipelines? existing))
        {
            return existing;
        }

        VertexAttribute* attributes = stackalloc VertexAttribute[4];
        VertexBufferLayout vertexLayout = MeshVertexLayout(attributes);
        bool multisampled = samples > 1;

        VertexAttribute* lineAttributes = stackalloc VertexAttribute[2];
        lineAttributes[0] = new VertexAttribute { Format = VertexFormat.Float32x3, Offset = 0, ShaderLocation = 0 };
        lineAttributes[1] = new VertexAttribute { Format = VertexFormat.Unorm8x4, Offset = 12, ShaderLocation = 1 };
        var lineLayout = new VertexBufferLayout { ArrayStride = LineVertex.Size, StepMode = VertexStepMode.Vertex, AttributeCount = 2, Attributes = lineAttributes };

        // One light per instance: position, size, colour, hours, strength, flags (a GlowPoint).
        VertexAttribute* glowAttributes = stackalloc VertexAttribute[6];
        glowAttributes[0] = new VertexAttribute { Format = VertexFormat.Float32x3, Offset = 0, ShaderLocation = 0 };
        glowAttributes[1] = new VertexAttribute { Format = VertexFormat.Float32, Offset = 12, ShaderLocation = 1 };
        glowAttributes[2] = new VertexAttribute { Format = VertexFormat.Unorm8x4, Offset = 16, ShaderLocation = 2 };
        glowAttributes[3] = new VertexAttribute { Format = VertexFormat.Uint32, Offset = 20, ShaderLocation = 3 };
        glowAttributes[4] = new VertexAttribute { Format = VertexFormat.Float32, Offset = 24, ShaderLocation = 4 };
        glowAttributes[5] = new VertexAttribute { Format = VertexFormat.Uint32, Offset = 28, ShaderLocation = 5 };
        var glowLayout = new VertexBufferLayout { ArrayStride = GlowPoint.Bytes, StepMode = VertexStepMode.Instance, AttributeCount = 6, Attributes = glowAttributes };

        var pipelines = new Pipelines(
            Create("vs_mesh", "fs_mesh", PrimitiveTopology.TriangleList, depthWrite: true, CompareFunction.Greater, Blending.None, &vertexLayout, _meshLayout),
            Create("vs_mesh", multisampled ? "fs_cutout" : "fs_cutout_hard", PrimitiveTopology.TriangleList, depthWrite: true, CompareFunction.Greater, Blending.None, &vertexLayout, _meshLayout, alphaToCoverage: multisampled),
            Create("vs_mesh", "fs_blend", PrimitiveTopology.TriangleList, depthWrite: false, CompareFunction.Greater, Blending.Straight, &vertexLayout, _meshLayout),
            Create("vs_mesh", "fs_blend", PrimitiveTopology.TriangleList, depthWrite: false, CompareFunction.GreaterEqual, Blending.Straight, &vertexLayout, _meshLayout, depthBias: true),
            Create("vs_wire", "fs_wire", PrimitiveTopology.LineList, depthWrite: false, CompareFunction.GreaterEqual, Blending.None, &vertexLayout, _frameOnlyLayout),
            Create("vs_grid", "fs_grid", PrimitiveTopology.TriangleList, depthWrite: false, CompareFunction.Greater, Blending.Premultiplied, null, _frameOnlyLayout))
        {
            LinePointer = new Pointer<RenderPipeline>(Create("vs_line", "fs_line", PrimitiveTopology.LineList, depthWrite: false, CompareFunction.Always, Blending.None, &lineLayout, _frameOnlyLayout)),
            SkyPointer = new Pointer<RenderPipeline>(Create("vs_sky", "fs_sky", PrimitiveTopology.TriangleList, depthWrite: false, CompareFunction.GreaterEqual, Blending.None, null, _frameOnlyLayout)),
            WaterPointer = new Pointer<RenderPipeline>(Create("vs_mesh", "fs_water", PrimitiveTopology.TriangleList, depthWrite: false, CompareFunction.Greater, Blending.Straight, &vertexLayout, _meshLayout)),
            GlowPointer = new Pointer<RenderPipeline>(Create("vs_glow", "fs_glow", PrimitiveTopology.TriangleList, depthWrite: false, CompareFunction.GreaterEqual, Blending.Additive, &glowLayout, _frameOnlyLayout)),
            MarkerPointer = new Pointer<RenderPipeline>(Create("vs_marker", "fs_marker", PrimitiveTopology.TriangleList, depthWrite: false, CompareFunction.GreaterEqual, Blending.Straight, &glowLayout, _frameOnlyLayout)),
        };
        _pipelines[(format, samples)] = pipelines;
        return pipelines;

        RenderPipeline* Create(string vertexEntry, string fragmentEntry, PrimitiveTopology topology, bool depthWrite, CompareFunction compare, Blending blending, VertexBufferLayout* vertices, PipelineLayout* layout, bool alphaToCoverage = false, bool depthBias = false)
        {
            nint vs = Marshal.StringToCoTaskMemUTF8(vertexEntry), fs = Marshal.StringToCoTaskMemUTF8(fragmentEntry);
            try
            {
                var premultiplied = new BlendState
                {
                    Color = new BlendComponent { Operation = BlendOperation.Add, SrcFactor = BlendFactor.One, DstFactor = BlendFactor.OneMinusSrcAlpha },
                    Alpha = new BlendComponent { Operation = BlendOperation.Add, SrcFactor = BlendFactor.One, DstFactor = BlendFactor.OneMinusSrcAlpha },
                };
                var straight = new BlendState
                {
                    Color = new BlendComponent { Operation = BlendOperation.Add, SrcFactor = BlendFactor.SrcAlpha, DstFactor = BlendFactor.OneMinusSrcAlpha },
                    Alpha = new BlendComponent { Operation = BlendOperation.Add, SrcFactor = BlendFactor.One, DstFactor = BlendFactor.OneMinusSrcAlpha },
                };
                var additive = new BlendState
                {
                    Color = new BlendComponent { Operation = BlendOperation.Add, SrcFactor = BlendFactor.One, DstFactor = BlendFactor.One },
                    Alpha = new BlendComponent { Operation = BlendOperation.Add, SrcFactor = BlendFactor.Zero, DstFactor = BlendFactor.One },
                };
                BlendState* blend = blending switch
                {
                    Blending.Premultiplied => &premultiplied,
                    Blending.Straight => &straight,
                    Blending.Additive => &additive,
                    _ => null,
                };
                var target = new ColorTargetState { Format = format, Blend = blend, WriteMask = ColorWriteMask.All };
                var fragment = new FragmentState { Module = _shader, EntryPoint = (byte*)fs, TargetCount = 1, Targets = &target };
                var depthStencil = new DepthStencilState
                {
                    Format = TextureFormat.Depth32float,
                    DepthWriteEnabled = depthWrite,
                    DepthCompare = compare,
                    StencilFront = new StencilFaceState { Compare = CompareFunction.Always },
                    StencilBack = new StencilFaceState { Compare = CompareFunction.Always },

                    // Reversed depth: a positive bias pulls decals towards the viewer, off the surface they lie on.
                    DepthBias = depthBias ? 2 : 0,
                    DepthBiasSlopeScale = depthBias ? 1.5f : 0,
                };
                var descriptor = new RenderPipelineDescriptor
                {
                    Layout = layout,
                    Vertex = new VertexState { Module = _shader, EntryPoint = (byte*)vs, BufferCount = vertices is null ? 0u : 1u, Buffers = vertices },
                    Primitive = new PrimitiveState { Topology = topology, FrontFace = FrontFace.Ccw, CullMode = CullMode.None },
                    DepthStencil = &depthStencil,
                    Multisample = new MultisampleState { Count = (uint)samples, Mask = uint.MaxValue, AlphaToCoverageEnabled = alphaToCoverage },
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
    }

    private void EnsurePickPipelines()
    {
        if (_pickOpaque is not null)
        {
            return;
        }

        VertexAttribute* attributes = stackalloc VertexAttribute[4];
        VertexBufferLayout vertexLayout = MeshVertexLayout(attributes);
        _pickOpaque = Create("fs_pick", &vertexLayout);
        _pickCutout = Create("fs_pick_cutout", &vertexLayout);

        RenderPipeline* Create(string fragmentEntry, VertexBufferLayout* vertices)
        {
            nint vs = Marshal.StringToCoTaskMemUTF8("vs_mesh"), fs = Marshal.StringToCoTaskMemUTF8(fragmentEntry);
            try
            {
                ColorTargetState* targets = stackalloc ColorTargetState[2];
                targets[0] = new ColorTargetState { Format = TextureFormat.R32Uint, WriteMask = ColorWriteMask.All };
                targets[1] = new ColorTargetState { Format = TextureFormat.R32float, WriteMask = ColorWriteMask.All };
                var fragment = new FragmentState { Module = _shader, EntryPoint = (byte*)fs, TargetCount = 2, Targets = targets };
                var depthStencil = new DepthStencilState
                {
                    Format = TextureFormat.Depth32float,
                    DepthWriteEnabled = true,
                    DepthCompare = CompareFunction.Greater,
                    StencilFront = new StencilFaceState { Compare = CompareFunction.Always },
                    StencilBack = new StencilFaceState { Compare = CompareFunction.Always },
                };
                var descriptor = new RenderPipelineDescriptor
                {
                    Layout = _meshLayout,
                    Vertex = new VertexState { Module = _shader, EntryPoint = (byte*)vs, BufferCount = 1, Buffers = vertices },
                    Primitive = new PrimitiveState { Topology = PrimitiveTopology.TriangleList, FrontFace = FrontFace.Ccw, CullMode = CullMode.None },
                    DepthStencil = &depthStencil,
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
    }

    private enum Blending
    {
        None,
        Premultiplied,
        Straight,
        Additive,
    }

    /// <summary>The shader's <c>Frame</c>, field for field.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct FrameUniform
    {
        public Matrix4x4 ViewProjection;
        public Matrix4x4 InverseViewProjection;
        public Vector4 Eye;
        public Vector4 Options;
        public Vector4 WireColor;
        public Vector4 Grid;
        public Vector4 GridCenter;
        public Vector4 Sun;
        public Vector4 Sky;
        public Vector4 Highlight;
        public Vector4 Light;
        public Vector4 Horizon;
        public Vector4 Glow;
        public Vector4 AmbientUp;
        public Vector4 AmbientDown;
        public Vector4 SunSky;
        public Vector4 Moon;
        public Vector4 Lamps;
        public Vector4 CameraRight;
        public Vector4 CameraUp;
        public Vector4 LampGridInfo;
    }

    /// <summary>A material's values as the shader reads them (a uniform, or one entry of the material table). 64 bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct MaterialUniform
    {
        public Vector4 Color;
        public uint HasDiffuse, HasNormal, DiffuseChannels, NormalChannels;
        public uint HasTexCoords, UsesColors, Alpha, Unused;
        public uint DiffuseSlot, NormalSlot, Unused2, Unused3;
    }

    /// <param name="First">Where the draw's instances start in the visible buffer.</param>
    private readonly record struct DrawItem(Resident Resident, MeshPart Part, GpuMaterial Material, DrawRange Range, int First);

    private sealed record Pipelines(
        Pointer<RenderPipeline> MeshPointer,
        Pointer<RenderPipeline> CutoutPointer,
        Pointer<RenderPipeline> BlendPointer,
        Pointer<RenderPipeline> DecalPointer,
        Pointer<RenderPipeline> WirePointer,
        Pointer<RenderPipeline> GridPointer)
    {
        public Pipelines(RenderPipeline* mesh, RenderPipeline* cutout, RenderPipeline* blend, RenderPipeline* decal, RenderPipeline* wire, RenderPipeline* grid)
            : this(new Pointer<RenderPipeline>(mesh), new Pointer<RenderPipeline>(cutout), new Pointer<RenderPipeline>(blend), new Pointer<RenderPipeline>(decal), new Pointer<RenderPipeline>(wire), new Pointer<RenderPipeline>(grid))
        {
        }

        public RenderPipeline* Mesh => MeshPointer.Value;

        public RenderPipeline* Cutout => CutoutPointer.Value;

        public RenderPipeline* Blend => BlendPointer.Value;

        public RenderPipeline* Decal => DecalPointer.Value;

        public RenderPipeline* Wire => WirePointer.Value;

        public RenderPipeline* Grid => GridPointer.Value;

        /// <summary>Overlay lines, drawn over everything.</summary>
        public Pointer<RenderPipeline> LinePointer { get; init; }

        public RenderPipeline* Line => LinePointer.Value;

        /// <summary>The sky, behind everything.</summary>
        public Pointer<RenderPipeline> SkyPointer { get; init; }

        public RenderPipeline* Sky => SkyPointer.Value;

        public Pointer<RenderPipeline> WaterPointer { get; init; }

        public RenderPipeline* Water => WaterPointer.Value;

        /// <summary>Lights glowing, added to what is there.</summary>
        public Pointer<RenderPipeline> GlowPointer { get; init; }

        /// <summary>Lights marked by the overlay.</summary>
        public Pointer<RenderPipeline> MarkerPointer { get; init; }
    }

    /// <summary>The ID pass's targets and the buffer its answer is read through.</summary>
    private sealed class PickTargets : IDisposable
    {
        private readonly GpuDevice _device;

        public PickTargets(GpuDevice device, int width, int height)
        {
            _device = device;
            Width = width;
            Height = height;
            Id = Create(TextureFormat.R32Uint, TextureUsage.RenderAttachment | TextureUsage.CopySrc, out TextureView* idView);
            IdView = idView;
            Distance = Create(TextureFormat.R32float, TextureUsage.RenderAttachment | TextureUsage.CopySrc, out TextureView* distanceView);
            DistanceView = distanceView;
            Depth = Create(TextureFormat.Depth32float, TextureUsage.RenderAttachment, out TextureView* depthView);
            DepthView = depthView;
            Readback = Rendering.Gpu.CreateBuffer(device, BufferUsage.MapRead | BufferUsage.CopyDst, 2 * PickRowBytes, "pick");
        }

        public int Width { get; }

        public int Height { get; }

        public Texture* Id { get; }

        public TextureView* IdView { get; }

        public Texture* Distance { get; }

        public TextureView* DistanceView { get; }

        public Texture* Depth { get; }

        public TextureView* DepthView { get; }

        public Buffer* Readback { get; }

        public bool Fits(int width, int height) => Width == width && Height == height;

        public void Dispose()
        {
            Destroy(Id, IdView);
            Destroy(Distance, DistanceView);
            Destroy(Depth, DepthView);
            Rendering.Gpu.Release(_device, Readback);
        }

        private void Destroy(Texture* texture, TextureView* view)
        {
            _device.Api.TextureViewRelease(view);
            _device.Api.TextureDestroy(texture);
            _device.Api.TextureRelease(texture);
        }

        private Texture* Create(TextureFormat format, TextureUsage usage, out TextureView* view)
        {
            var descriptor = new TextureDescriptor
            {
                Usage = usage,
                Dimension = TextureDimension.Dimension2D,
                Size = new Extent3D((uint)Width, (uint)Height, 1),
                Format = format,
                MipLevelCount = 1,
                SampleCount = 1,
            };
            Texture* texture = _device.Api.DeviceCreateTexture(_device.Device, &descriptor);
            view = _device.Api.TextureCreateView(texture, null);
            return texture;
        }
    }

    /// <summary>One texture shared by every material that names it.</summary>
    private sealed class TextureSlot(TextureDesc desc)
    {
        public TextureDesc Desc { get; } = desc;

        public GpuTexture? Texture { get; set; }

        public int References { get; set; }

        public bool Failed { get; set; }

        /// <summary>Its place in the texture binding array, or −1 (not uploaded, no room, or no binding arrays).</summary>
        public int Table { get; set; } = -1;
    }

    /// <summary>A material as bound for one kind of part: its own uniform and bind group, or an entry of the material table.</summary>
    private sealed class GpuMaterial(MaterialDesc desc, MeshPartFlags flags, Pointer<Buffer> uniform) : IDisposable
    {
        public MaterialDesc Desc { get; } = desc;

        public MeshPartFlags Flags { get; } = flags;

        public Buffer* Uniform { get; } = uniform.Value;

        public BindGroup* Group { get; set; }

        /// <summary>With binding arrays: its entry in the material table (0 is the shared default).</summary>
        public int Record { get; init; }

        /// <summary>A texture it names is still loading; it is bound again when that arrives.</summary>
        public bool Pending { get; set; }

        public GpuDevice? Device { get; init; }

        public void Dispose()
        {
            if (Group is not null)
            {
                Device!.Api.BindGroupRelease(Group);
            }

            if (Uniform is not null)
            {
                Rendering.Gpu.Release(Device!, Uniform);
            }
        }
    }

    /// <summary>An archetype's content on the GPU.</summary>
    private sealed class Resident(GpuMesh mesh, IReadOnlyList<MaterialDesc> materials) : IDisposable
    {
        public GpuMesh Mesh { get; } = mesh;

        public IReadOnlyList<MaterialDesc> Materials { get; } = materials;

        public Dictionary<(int, MeshPartFlags), GpuMaterial> Bound { get; } = [];

        public List<object> TextureKeys { get; } = [];

        public GpuMaterial MaterialFor(MeshPart part) => Bound[(part.Material, part.Flags)];

        public void Dispose()
        {
            foreach (GpuMaterial material in Bound.Values)
            {
                material.Dispose();
            }

            Mesh.Dispose();
        }
    }

    /// <summary>Everything the renderer keeps for one scene.</summary>
    private sealed class SceneState : IDisposable
    {
        private readonly SceneRenderer _owner;
        private readonly GpuDevice _device;
        private readonly ResidencyCache<int, Resident> _residents;
        private readonly Dictionary<object, TextureSlot> _textures = [];
        private readonly ConcurrentDictionary<object, TextureDesc> _textureDescs = new();
        private readonly StreamingQueue<int, ArchetypeContent> _archetypeQueue;
        private readonly StreamingQueue<object, PreparedTexture> _textureQueue;
        private readonly HashSet<int> _failed = [];
        private readonly Dictionary<int, float> _distances = [];
        private readonly Dictionary<int, long> _wanted = [];
        private readonly HashSet<GpuMaterial> _pending = [];

        // Materials waiting for each texture, and the textures that arrived (or failed) since the last rebind.
        private readonly Dictionary<object, List<GpuMaterial>> _waiting = [];
        private readonly HashSet<object> _arrived = [];
        private Buffer* _instances;
        private ulong _instanceCapacity;
        private Buffer* _visible;
        private ulong _visibleCapacity;
        private long _textureBytes;
        private int _maxTextureSize = TexturePreparer.DefaultMaxSize;
        private int _gridVersion = -1;

        // With binding arrays: the texture array's views (slots 0 and 1 are white and a flat normal),
        // the material table, their free entries, and whether the table's bind group must be made again.
        private readonly nint[] _tableViews;
        private readonly Stack<int> _freeSlots = new();
        private readonly Stack<int> _freeRecords = new();
        private int _nextRecord = 1;
        private Buffer* _materials;
        private bool _tableChanged = true;
        private uint[] _entries = [];
        private readonly List<(int Archetype, MeshVertex[] Vertices)> _vertexUpdates = [];
        private int _linesVersion = -1;
        private int _glowsVersion = -1;
        private GlowPoint[]? _nearGlowSource;
        private readonly GlowBuffer _farGlows;
        private readonly GlowBuffer _nearGlows;
        private ulong _lineCapacity;

        /// <summary>The overlay lines on the GPU, two vertices each.</summary>
        public Buffer* LineBuffer { get; private set; }

        /// <summary>The scene's own lights (the world's far lights), one GlowPoint each.</summary>
        public Buffer* FarGlowBuffer => _farGlows.Buffer;

        public int FarGlowCount => _farGlows.Count;

        /// <summary>The lights of the instance set drawn (the lamps near the camera).</summary>
        public Buffer* NearGlowBuffer => _nearGlows.Buffer;

        public int NearGlowCount => _nearGlows.Count;

        public int LineCount { get; private set; }

        public SceneState(SceneRenderer owner, RenderScene scene)
        {
            _owner = owner;
            _device = owner._device;
            LampGrid = new LampGrid(_device);
            LampGrid.EnsureBuffers();
            _farGlows = new GlowBuffer(_device, "far glows");
            _nearGlows = new GlowBuffer(_device, "near glows");
            Scene = scene;
            _residents = new ResidencyCache<int, Resident>(long.MaxValue, (id, resident) =>
            {
                Release(resident);
                _distances.Remove(id);
                Scene.SetStatus(id, ArchetypeStatus.NotLoaded);
            });
            _archetypeQueue = new StreamingQueue<int, ArchetypeContent>((id, token) => Snapshot!.Archetypes[id].Load(token), workers: Math.Max(1, scene.LoaderThreads), "Angel9 archetypes");
            _textureQueue = new StreamingQueue<object, PreparedTexture>(LoadTexture, workers: Math.Clamp(Environment.ProcessorCount / 4, 2, 6), "Angel9 textures");
            _archetypeQueue.Loaded += () => _owner.ContentArrived?.Invoke();
            _textureQueue.Loaded += () => _owner.ContentArrived?.Invoke();

            _tableViews = new nint[owner._tableSize];
            if (owner._bindless)
            {
                // Free slots point at the white texture; 0 and 1 stay white and a flat normal for materials without maps.
                Array.Fill(_tableViews, (nint)owner._white.View);
                _tableViews[1] = (nint)owner._flatNormal.View;
                for (int slot = _tableViews.Length - 1; slot >= 2; slot--)
                {
                    _freeSlots.Push(slot);
                }

                _materials = Rendering.Gpu.CreateBuffer(_device, BufferUsage.Storage | BufferUsage.CopyDst, (ulong)(TableMaterials * sizeof(MaterialUniform)), "materials");
                var fallback = new MaterialUniform { Color = MaterialDesc.Untextured, NormalSlot = 1 };
                _device.Api.QueueWriteBuffer(_device.Queue, _materials, 0, &fallback, (nuint)sizeof(MaterialUniform));
            }
        }

        public RenderScene Scene { get; }

        /// <summary>With binding arrays: every texture, the sampler and the material table, bound once per pass.</summary>
        public BindGroup* TableGroup { get; private set; }

        /// <summary>The scene as the current frame draws it.</summary>
        public SceneSnapshot? Snapshot { get; private set; }

        public ConcurrentQueue<string> Problems { get; } = new();

        public int ProblemCount { get; private set; }

        public string? LastProblem { get; private set; }

        public BindGroup* FrameGroup { get; private set; }

        public Vector4 GridParameters { get; private set; }

        public Vector4 GridCenter { get; private set; }

        public long GpuBytes => _residents.UsedBytes + _textureBytes;

        public int ResidentCount => _residents.Count;

        public int Loading => _archetypeQueue.Waiting + _archetypeQueue.InFlight + _textureQueue.Waiting + _textureQueue.InFlight;

        public Resident ResidentAt(int archetype)
        {
            _residents.TryGet(archetype, _owner._frame, out Resident resident);
            return resident;
        }

        public void Prepare(in CameraView view, RenderSettings settings, long frame, int heightPixels)
        {
            _maxTextureSize = settings.MaxTextureSize;
            SyncSnapshot();
            if (settings.Grid && _gridVersion != Snapshot!.Version)
            {
                UpdateGrid();
            }

            TakeLoads(frame, settings.UploadMilliseconds);
            UploadVertexUpdates();
            UploadLines();
            if (Scene.GlowsVersion != _glowsVersion)
            {
                _glowsVersion = Scene.GlowsVersion;
                _farGlows.Upload(Scene.Glows);
            }

            if (!ReferenceEquals(Snapshot!.Glows, _nearGlowSource))
            {
                _nearGlowSource = Snapshot.Glows;
                _nearGlows.Upload(Snapshot.Glows);
            }

            SceneSnapshot snapshot = Snapshot!;

            InstanceCuller.Cull(snapshot, view, settings.LodPolicy, a => _residents.Contains(a), a => _residents.Peek(a, out Resident r) ? r.Mesh.Lods.Count : 1, _owner._cull, settings.MinPixels / 2 / view.PixelsPerUnitAtOne(Math.Max(1, heightPixels)));
            foreach ((int archetype, float distance) in _owner._cull.Missing)
            {
                if (_failed.Contains(archetype))
                {
                    continue;
                }

                // Asked again only when the distance changed noticeably, so a moving camera does not churn the queue.
                _wanted[archetype] = frame;
                if (!_distances.TryGetValue(archetype, out float asked) || MathF.Abs(asked - distance) > Math.Max(4, asked * 0.15f))
                {
                    _distances[archetype] = distance;
                    _archetypeQueue.Request(archetype, distance);
                }
            }

            // What the scene wants loaded though it is out of view (what held stand-ins wait for),
            // after what is in view; kept from eviction like what is drawn.
            foreach ((int archetype, float distance) in snapshot.Prefetch)
            {
                if ((uint)archetype >= (uint)snapshot.Archetypes.Count || _failed.Contains(archetype) || _residents.TryGet(archetype, frame, out _))
                {
                    continue;
                }

                float priority = distance + 1000;
                _wanted[archetype] = frame;
                if (!_distances.TryGetValue(archetype, out float asked) || MathF.Abs(asked - priority) > Math.Max(4, asked * 0.15f))
                {
                    _distances[archetype] = priority;
                    _archetypeQueue.Request(archetype, priority);
                }
            }

            // What no frame has asked for in a while (the camera moved on) need not load.
            if (frame % 30 == 0 && _wanted.Count > 0)
            {
                _archetypeQueue.Prune(id => _wanted.TryGetValue(id, out long last) && last >= frame - RequestLifetimeFrames);
                foreach (int id in _wanted.Where(w => w.Value < frame - RequestLifetimeFrames).Select(w => w.Key).ToArray())
                {
                    _wanted.Remove(id);
                    _distances.Remove(id);
                }
            }

            // Touch what this frame draws, then evict what it does not beyond the budget.
            foreach (DrawRange range in _owner._cull.Ranges)
            {
                _residents.TryGet(range.Archetype, frame, out _);
            }

            _residents.Budget = Math.Max(0, settings.MemoryBudget - _textureBytes);
            _residents.Trim(frame);

            if (!_owner._bindless)
            {
                UploadVisible();
            }

            RebindPendingMaterials();
            if (_owner._bindless && _tableChanged)
            {
                RebuildTable();
            }
        }

        /// <summary>
        /// With binding arrays: lays each draw's instances out in the visible buffer with its
        /// material, as (instance, material) pairs, and points the draw at its run.
        /// </summary>
        /// <summary>The lamps that light surfaces, sorted into their grid around the camera.</summary>
        public LampGrid LampGrid { get; }

        /// <summary>Sorts the lamps lit at <paramref name="hour"/> into the grid around <paramref name="eye"/> if needed.</summary>
        public void UpdateLamps(Vector3 eye, int hour, bool on)
        {
            if (Snapshot is { } snapshot && LampGrid.Update(Scene, snapshot, eye, hour, on))
            {
                RebuildFrameGroup();
            }
        }

        /// <summary>Culls for a shadow cascade: what is resident only (nothing is loaded for shadows alone).</summary>
        public void CullShadows(in CameraView view, RenderSettings settings, CullResult cull, float minAngularRadius)
        {
            if (Snapshot is not { } snapshot)
            {
                return;
            }

            InstanceCuller.Cull(snapshot, view, settings.LodPolicy, a => snapshot.Archetypes[a].CastsShadows && _residents.Contains(a), a => _residents.Peek(a, out Resident r) ? r.Mesh.Lods.Count : 1, cull, minAngularRadius, residentOnly: true);
        }

        public void UploadEntries(List<(List<DrawItem> Items, CullResult Cull)> lists)
        {
            int total = 0;
            foreach ((List<DrawItem> items, _) in lists)
            {
                foreach (DrawItem item in items)
                {
                    total += item.Range.Count;
                }
            }

            if (_entries.Length < total * 2)
            {
                _entries = new uint[Math.Max(total * 2, _entries.Length * 2)];
            }

            int next = 0;
            foreach ((List<DrawItem> items, CullResult cull) in lists)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    DrawItem item = items[i];
                    uint record = (uint)item.Material.Record;
                    ReadOnlySpan<uint> visible = cull.Visible.AsSpan(item.Range.First, item.Range.Count);
                    for (int k = 0; k < visible.Length; k++)
                    {
                        _entries[(next + k) * 2] = visible[k];
                        _entries[((next + k) * 2) + 1] = record;
                    }

                    items[i] = item with { First = next };
                    next += visible.Length;
                }
            }

            ulong bytes = (ulong)Math.Max(4, total * 2) * 4;
            if (_visible is null || bytes > _visibleCapacity)
            {
                Rendering.Gpu.Release(_device, _visible);
                _visibleCapacity = Math.Max(bytes, _visibleCapacity * 2);
                _visible = Rendering.Gpu.CreateBuffer(_device, BufferUsage.Storage | BufferUsage.CopyDst, _visibleCapacity, "visible");
                RebuildFrameGroup();
            }

            if (total > 0)
            {
                Rendering.Gpu.Write<uint>(_device, _visible, 0, _entries.AsSpan(0, total * 2));
            }
        }

        public void Dispose()
        {
            _archetypeQueue.Dispose();
            _textureQueue.Dispose();
            _residents.Clear();
            foreach (TextureSlot slot in _textures.Values)
            {
                slot.Texture?.Dispose();
            }

            _textures.Clear();
            if (FrameGroup is not null)
            {
                _device.Api.BindGroupRelease(FrameGroup);
            }

            if (TableGroup is not null)
            {
                _device.Api.BindGroupRelease(TableGroup);
            }

            Rendering.Gpu.Release(_device, _instances);
            Rendering.Gpu.Release(_device, _visible);
            Rendering.Gpu.Release(_device, _materials);
            Rendering.Gpu.Release(_device, LineBuffer);
            _farGlows.Dispose();
            _nearGlows.Dispose();
            LampGrid.Dispose();
        }

        /// <summary>Makes the binding array's bind group again, after textures came or went.</summary>
        private void RebuildTable()
        {
            _tableChanged = false;
            if (TableGroup is not null)
            {
                _device.Api.BindGroupRelease(TableGroup);
            }

            fixed (nint* views = _tableViews)
            {
                var array = new BindGroupEntryExtras
                {
                    Chain = new ChainedStruct { SType = (SType)NativeSType.STypeBindGroupEntryExtras },
                    TextureViews = (TextureView**)views,
                    TextureViewCount = (nuint)_tableViews.Length,
                };
                BindGroupEntry* entries = stackalloc BindGroupEntry[3];
                entries[0] = new BindGroupEntry { NextInChain = (ChainedStruct*)&array, Binding = 0 };
                entries[1] = new BindGroupEntry { Binding = 1, Sampler = _owner._sampler };
                entries[2] = new BindGroupEntry { Binding = 2, Buffer = _materials, Size = WholeSize };
                var descriptor = new BindGroupDescriptor { Layout = _owner._materialLayout, EntryCount = 3, Entries = entries };
                TableGroup = _device.Api.DeviceCreateBindGroup(_device.Device, &descriptor);
            }
        }

        /// <summary>Writes the newest vertices of CPU-moved meshes over their GPU copies.</summary>
        private void UploadVertexUpdates()
        {
            _vertexUpdates.Clear();
            if (!Scene.TakeVertexUpdates(_vertexUpdates))
            {
                return;
            }

            foreach ((int archetype, MeshVertex[] vertices) in _vertexUpdates)
            {
                if (_residents.Peek(archetype, out Resident resident) && resident.Mesh.VertexCount == vertices.Length)
                {
                    Rendering.Gpu.Write<MeshVertex>(_device, resident.Mesh.Vertices, 0, vertices);
                }
            }
        }

        private void UploadLines()
        {
            int version = Scene.LinesVersion;
            if (version == _linesVersion)
            {
                return;
            }

            _linesVersion = version;
            LineVertex[] lines = Scene.Lines;
            LineCount = lines.Length & ~1;
            if (LineCount == 0)
            {
                return;
            }

            ulong bytes = (ulong)LineCount * LineVertex.Size;
            if (LineBuffer is null || bytes > _lineCapacity)
            {
                Rendering.Gpu.Release(_device, LineBuffer);
                _lineCapacity = Math.Max(bytes, _lineCapacity * 2);
                LineBuffer = Rendering.Gpu.CreateBuffer(_device, BufferUsage.Vertex | BufferUsage.CopyDst, _lineCapacity, "lines");
            }

            Rendering.Gpu.Write<LineVertex>(_device, LineBuffer, 0, lines.AsSpan(0, LineCount));
        }

        private PreparedTexture? LoadTexture(object key, CancellationToken token)
        {
            if (!_textureDescs.TryGetValue(key, out TextureDesc? desc))
            {
                return null;
            }

            return desc switch
            {
                StoredTextureDesc stored => TexturePreparer.Prepare(stored.Texture, _device.SupportsBc, _maxTextureSize),
                PreparedTextureDesc prepared => prepared.Texture,
                _ => null,
            };
        }

        private void SyncSnapshot()
        {
            SceneSnapshot snapshot = Scene.Snapshot();
            if (ReferenceEquals(snapshot, Snapshot))
            {
                return;
            }

            Snapshot = snapshot;
            ulong bytes = (ulong)Math.Max(1, snapshot.Instances.Length) * InstanceData.Size;
            if (_instances is null || bytes > _instanceCapacity)
            {
                Rendering.Gpu.Release(_device, _instances);
                _instanceCapacity = Math.Max(bytes, _instanceCapacity * 2);
                _instances = Rendering.Gpu.CreateBuffer(_device, BufferUsage.Storage | BufferUsage.CopyDst, _instanceCapacity, "instances");
                RebuildFrameGroup();
            }

            Rendering.Gpu.Write<InstanceData>(_device, _instances, 0, snapshot.Instances);

            // Content already in memory goes up at once, so the first frame shows it.
            for (int a = 0; a < snapshot.Archetypes.Count; a++)
            {
                if (!snapshot.Archetypes[a].IsStreamed && snapshot.Ranges[a].Count > 0 && !_residents.Contains(a) && !_failed.Contains(a))
                {
                    Upload(a, snapshot.Archetypes[a].Load(CancellationToken.None), null, _owner._frame);
                }
            }
        }

        private void UpdateGrid()
        {
            SceneSnapshot snapshot = Snapshot!;
            _gridVersion = snapshot.Version;
            BoundingSphere bounds = Scene.Bounds();
            float radius = Math.Max(bounds.Radius, 1e-3f);
            float spacing = MathF.Pow(10, MathF.Floor(MathF.Log10(radius * 0.5f)));
            float floor = Scene.Floor ?? (snapshot.Spheres.Length == 0 ? 0 : snapshot.Spheres.Min(s => s.Z - s.W));
            GridParameters = new Vector4(floor, spacing, radius * 6, 1);
            GridCenter = new Vector4(bounds.Center.X, bounds.Center.Y, 0, 0);
        }

        private void TakeLoads(long frame, double uploadMilliseconds)
        {
            // Meshes go up within the frame's time budget, nearest first as they were loaded; at least one per frame.
            long start = Stopwatch.GetTimestamp();
            int uploaded = 0;
            do
            {
                _owner._loadedArchetypes.Clear();
                if (_archetypeQueue.TakeLoaded(_owner._loadedArchetypes, 1) == 0)
                {
                    break;
                }

                (int id, ArchetypeContent? content, Exception? error) = _owner._loadedArchetypes[0];
                Upload(id, content, error, frame);
                uploaded++;
            }
            while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < uploadMilliseconds);

            _owner._loadedTextures.Clear();
            long bytes = 0;
            while (bytes < TextureUploadBytesPerFrame && _textureQueue.TakeLoaded(_owner._loadedTextures, 1) > 0)
            {
                (object key, PreparedTexture? prepared, Exception? error) = _owner._loadedTextures[^1];
                if (!_textures.TryGetValue(key, out TextureSlot? slot))
                {
                    continue; // no longer wanted
                }

                if (prepared is null)
                {
                    slot.Failed = true;
                    _arrived.Add(key);
                    Report($"texture {Describe(slot.Desc)}: {error?.Message ?? "not found"}");
                    continue;
                }

                slot.Texture = GpuTexture.Upload(_device, prepared);
                _textureBytes += slot.Texture.Bytes;
                bytes += slot.Texture.Bytes;
                _arrived.Add(key);
                if (_owner._bindless && _freeSlots.TryPop(out int table))
                {
                    slot.Table = table;
                    _tableViews[table] = (nint)slot.Texture.View;
                    _tableChanged = true;
                }
                if (Stopwatch.GetElapsedTime(start).TotalMilliseconds > uploadMilliseconds * 2)
                {
                    break;
                }
            }

            while (Problems.Count > 32 && Problems.TryDequeue(out _))
            {
            }
        }

        private void Upload(int id, ArchetypeContent? content, Exception? error, long frame)
        {
            if (content is null || content.Mesh.Vertices.Length == 0 || content.Mesh.Indices.Length == 0)
            {
                _failed.Add(id);
                Scene.SetStatus(id, ArchetypeStatus.Failed);
                Report($"{Snapshot!.Archetypes[id].Name}: {error?.Message ?? "nothing to draw"}");
                return;
            }

            if (_residents.Contains(id))
            {
                return;
            }

            if (content.LodDistances is { Length: > 0 } distances)
            {
                Snapshot!.Archetypes[id].LodDistances = distances;
            }

            var mesh = new GpuMesh(_device, content.Mesh);
            var resident = new Resident(mesh, content.Materials);
            float priority = _distances.GetValueOrDefault(id);
            foreach (MeshLod lod in content.Mesh.Lods)
            {
                foreach (MeshPart part in lod.Parts)
                {
                    if (!resident.Bound.ContainsKey((part.Material, part.Flags)))
                    {
                        MaterialDesc desc = part.Material >= 0 && part.Material < content.Materials.Count ? content.Materials[part.Material] : new MaterialDesc("default");
                        resident.Bound[(part.Material, part.Flags)] = CreateMaterial(desc, part.Flags, resident, priority);
                    }
                }
            }

            _residents.Add(id, resident, mesh.Bytes, frame);
            Scene.SetStatus(id, ArchetypeStatus.Resident);
        }

        private void Report(string problem)
        {
            Problems.Enqueue(problem);
            ProblemCount++;
            LastProblem = problem;
        }

        private static string Describe(TextureDesc desc) => desc switch
        {
            StoredTextureDesc stored => stored.Texture.Texture.Name,
            PreparedTextureDesc prepared => prepared.Texture.Name,
            _ => "?",
        };

        private GpuMaterial CreateMaterial(MaterialDesc desc, MeshPartFlags flags, Resident resident, float priority)
        {
            GpuMaterial material;
            if (_owner._bindless)
            {
                // An entry of the material table; when the table is full, the shared default (0).
                int record = _freeRecords.TryPop(out int free) ? free : _nextRecord < TableMaterials ? _nextRecord++ : 0;
                material = new GpuMaterial(desc, flags, new Pointer<Buffer>(null)) { Device = _device, Record = record };
            }
            else
            {
                Buffer* uniform = Rendering.Gpu.CreateBuffer(_device, BufferUsage.Uniform | BufferUsage.CopyDst, (ulong)sizeof(MaterialUniform), desc.Name);
                material = new GpuMaterial(desc, flags, new Pointer<Buffer>(uniform)) { Device = _device };
            }
            foreach (TextureDesc? texture in new[] { desc.Diffuse, desc.Normal })
            {
                if (texture is null)
                {
                    continue;
                }

                if (!_textures.TryGetValue(texture.Key, out TextureSlot? slot))
                {
                    slot = new TextureSlot(texture);
                    _textures[texture.Key] = slot;
                    _textureDescs[texture.Key] = texture;
                    _textureQueue.Request(texture.Key, priority);
                }

                slot.References++;
                resident.TextureKeys.Add(texture.Key);
            }

            Bind(material);
            return material;
        }

        private void Bind(GpuMaterial material)
        {
            TextureSlot? diffuse = material.Desc.Diffuse is { } d ? _textures.GetValueOrDefault(d.Key) : null;
            TextureSlot? normal = material.Desc.Normal is { } n ? _textures.GetValueOrDefault(n.Key) : null;
            material.Pending = (diffuse is { Texture: null, Failed: false }) || (normal is { Texture: null, Failed: false });
            if (material.Pending)
            {
                _pending.Add(material);
                foreach (TextureDesc? texture in new[] { material.Desc.Diffuse, material.Desc.Normal })
                {
                    if (texture is not null && _textures.GetValueOrDefault(texture.Key) is { Texture: null, Failed: false })
                    {
                        (_waiting.TryGetValue(texture.Key, out List<GpuMaterial>? list) ? list : _waiting[texture.Key] = []).Add(material);
                    }
                }
            }
            else
            {
                _pending.Remove(material);
            }

            if (_owner._bindless)
            {
                // A texture without a place in the array (it is full) is left out, as if missing.
                diffuse = diffuse is { Table: >= 0 } ? diffuse : null;
                normal = normal is { Table: >= 0 } ? normal : null;
            }

            var values = new MaterialUniform
            {
                Color = material.Desc.BaseColor,
                HasDiffuse = diffuse?.Texture is null ? 0u : 1u,
                HasNormal = normal?.Texture is null ? 0u : 1u,
                DiffuseChannels = Channels(diffuse?.Texture),
                NormalChannels = Channels(normal?.Texture),
                HasTexCoords = (material.Flags & MeshPartFlags.TexCoords) != 0 ? 1u : 0u,
                UsesColors = (material.Flags & MeshPartFlags.VertexColors) != 0 ? 1u : 0u,
                Alpha = (uint)material.Desc.Alpha,
                DiffuseSlot = diffuse?.Texture is null ? 0u : (uint)diffuse.Table,
                NormalSlot = normal?.Texture is null ? 1u : (uint)normal.Table,
            };
            if (_owner._bindless)
            {
                if (material.Record > 0)
                {
                    _device.Api.QueueWriteBuffer(_device.Queue, _materials, (ulong)(material.Record * sizeof(MaterialUniform)), &values, (nuint)sizeof(MaterialUniform));
                }

                return;
            }

            _device.Api.QueueWriteBuffer(_device.Queue, material.Uniform, 0, &values, (nuint)sizeof(MaterialUniform));

            BindGroupEntry* entries = stackalloc BindGroupEntry[4];
            entries[0] = new BindGroupEntry { Binding = 0, Buffer = material.Uniform, Size = (ulong)sizeof(MaterialUniform) };
            entries[1] = new BindGroupEntry { Binding = 1, TextureView = (diffuse?.Texture ?? _owner._white).View };
            entries[2] = new BindGroupEntry { Binding = 2, TextureView = (normal?.Texture ?? _owner._flatNormal).View };
            entries[3] = new BindGroupEntry { Binding = 3, Sampler = _owner._sampler };
            var descriptor = new BindGroupDescriptor { Layout = _owner._materialLayout, EntryCount = 4, Entries = entries };
            if (material.Group is not null)
            {
                _device.Api.BindGroupRelease(material.Group);
            }

            material.Group = _device.Api.DeviceCreateBindGroup(_device.Device, &descriptor);

            static uint Channels(GpuTexture? texture) =>
                texture is null ? 0u : (uint)texture.Format.Channels | (texture.Format.Signed ? 4u : 0u);
        }

        /// <summary>After textures arrive, binds again the materials that were waiting for those (with whatever has come so far).</summary>
        private void RebindPendingMaterials()
        {
            if (_arrived.Count == 0)
            {
                return;
            }

            var rebind = new HashSet<GpuMaterial>();
            foreach (object key in _arrived)
            {
                if (_waiting.Remove(key, out List<GpuMaterial>? materials))
                {
                    foreach (GpuMaterial material in materials)
                    {
                        if (_pending.Contains(material))
                        {
                            rebind.Add(material);
                        }
                    }
                }
            }

            _arrived.Clear();
            foreach (GpuMaterial material in rebind)
            {
                Bind(material);
            }
        }

        private void Release(Resident resident)
        {
            foreach (GpuMaterial material in resident.Bound.Values)
            {
                _pending.Remove(material);
                if (material.Record > 0)
                {
                    _freeRecords.Push(material.Record);
                }
            }

            foreach (object key in resident.TextureKeys)
            {
                if (_textures.TryGetValue(key, out TextureSlot? slot) && --slot.References <= 0)
                {
                    if (slot.Table >= 0)
                    {
                        // Its place in the array goes back to white before the texture goes; the table is made again this frame.
                        _tableViews[slot.Table] = (nint)_owner._white.View;
                        _freeSlots.Push(slot.Table);
                        slot.Table = -1;
                        _tableChanged = true;
                    }

                    if (slot.Texture is { } texture)
                    {
                        _textureBytes -= texture.Bytes;
                        texture.Dispose();
                    }

                    _textureQueue.Cancel(key);
                    _textures.Remove(key);
                    _textureDescs.TryRemove(key, out _);
                    _waiting.Remove(key);
                }
            }

            resident.Dispose();
        }

        private void UploadVisible()
        {
            CullResult cull = _owner._cull;
            ulong bytes = (ulong)Math.Max(4, cull.VisibleCount) * 4;
            if (_visible is null || bytes > _visibleCapacity)
            {
                Rendering.Gpu.Release(_device, _visible);
                _visibleCapacity = Math.Max(bytes, _visibleCapacity * 2);
                _visible = Rendering.Gpu.CreateBuffer(_device, BufferUsage.Storage | BufferUsage.CopyDst, _visibleCapacity, "visible");
                RebuildFrameGroup();
            }

            if (cull.VisibleCount > 0)
            {
                Rendering.Gpu.Write<uint>(_device, _visible, 0, cull.Visible.AsSpan(0, cull.VisibleCount));
            }
        }

        private void RebuildFrameGroup()
        {
            if (_instances is null || _visible is null)
            {
                return;
            }

            if (FrameGroup is not null)
            {
                _device.Api.BindGroupRelease(FrameGroup);
            }

            BindGroupEntry* entries = stackalloc BindGroupEntry[6];
            entries[0] = new BindGroupEntry { Binding = 0, Buffer = _owner._frameUniform, Size = (ulong)sizeof(FrameUniform) };
            entries[1] = new BindGroupEntry { Binding = 1, Buffer = _instances, Size = WholeSize };
            entries[2] = new BindGroupEntry { Binding = 2, Buffer = _visible, Size = WholeSize };
            entries[3] = new BindGroupEntry { Binding = 3, Buffer = LampGrid.Lamps, Size = WholeSize };
            entries[4] = new BindGroupEntry { Binding = 4, Buffer = LampGrid.Cells, Size = WholeSize };
            entries[5] = new BindGroupEntry { Binding = 5, Buffer = LampGrid.Indices, Size = WholeSize };
            var descriptor = new BindGroupDescriptor { Layout = _owner._frameLayout, EntryCount = 6, Entries = entries };
            FrameGroup = _device.Api.DeviceCreateBindGroup(_device.Device, &descriptor);
        }
    }
}

/// <summary>Lights on the GPU, one <see cref="GlowPoint"/> per instance of a sprite; grows as needed.</summary>
internal sealed unsafe class GlowBuffer(GpuDevice device, string label) : IDisposable
{
    private ulong _capacity;

    public Silk.NET.WebGPU.Buffer* Buffer { get; private set; }

    public int Count { get; private set; }

    public void Upload(GlowPoint[] glows)
    {
        Count = glows.Length;
        if (Count == 0)
        {
            return;
        }

        ulong bytes = (ulong)Count * GlowPoint.Bytes;
        if (Buffer is null || bytes > _capacity)
        {
            Rendering.Gpu.Release(device, Buffer);
            _capacity = Math.Max(bytes, _capacity * 2);
            Buffer = Rendering.Gpu.CreateBuffer(device, BufferUsage.Vertex | BufferUsage.CopyDst, _capacity, label);
        }

        Rendering.Gpu.Write<GlowPoint>(device, Buffer, 0, glows);
    }

    public void Dispose()
    {
        Rendering.Gpu.Release(device, Buffer);
        Buffer = null;
    }
}

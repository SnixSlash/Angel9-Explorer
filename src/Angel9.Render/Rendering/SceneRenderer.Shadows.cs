using System.Numerics;
using System.Runtime.InteropServices;
using Angel9.Render.Scene;
using Silk.NET.WebGPU;
using Buffer = Silk.NET.WebGPU.Buffer;

namespace Angel9.Render.Rendering;

/// <summary>
/// Sun shadows: three cascades of a depth map drawn from the sun, each fitted around a band of
/// distance from the camera (to 40, 160 and 600 m). Casters are culled per cascade with the
/// camera's levels of detail, and drawn depth only (cut-outs test their alpha). Only with
/// texture binding arrays (each cascade's draws get their own run of entries).
/// </summary>
public sealed unsafe partial class SceneRenderer
{
    private const int Cascades = 3;
    private const int ShadowSize = 2048;
    private const int CasterStride = 256;

    /// <summary>Where each cascade ends, in metres from the eye; shadows fade out over the last stretch.</summary>
    private static readonly float[] CascadeEnds = [40, 160, 600];
    private const float FadeFrom = 520;

    /// <summary>
    /// The smallest caster per cascade, as its radius over its distance from the eye: a 0.3 m pole
    /// still casts close by, a car past 160 m, a house past 600 m; smaller ones would make a pixel of
    /// shadow at a draw call each.
    /// </summary>
    private static readonly float[] MinCasterSize = [0.002f, 0.008f, 0.02f];

    private readonly CullResult[] _shadowCulls = [new(), new(), new()];
    private readonly List<DrawItem>[][] _shadowPasses = [[[], []], [[], []], [[], []]];
    private readonly Fitted[] _fitted = new Fitted[Cascades];
    private readonly bool[] _redraw = new bool[Cascades];

    /// <summary>How much wider than the view's slice a cascade is fitted, so it lasts while the camera moves.</summary>
    private const float FitMargin = 1.3f;

    /// <summary>Frames between redraws of a cascade only because more models have loaded.</summary>
    private const int RefreshFrames = 8;

    private BindGroupLayout* _shadowSampleLayout;
    private BindGroupLayout* _casterLayout;
    private PipelineLayout* _casterPipelineLayout;
    private Texture* _shadowTexture;
    private TextureView* _shadowArrayView;
    private readonly nint[] _shadowLayerViews = new nint[Cascades];
    private Sampler* _shadowSampler;
    private Buffer* _shadowUniform;
    private Buffer* _casterUniform;
    private BindGroup* _shadowSampleGroup;
    private BindGroup* _casterGroup;
    private RenderPipeline* _shadowOpaque;
    private RenderPipeline* _shadowCutout;
    private bool _shadowsThisFrame;

    /// <summary>Shadow casters drawn in the last frame, over all cascades.</summary>
    private int _shadowDraws;

    /// <summary>The group the main passes bind as 2: the shadow map, its sampler and the cascades.</summary>
    private BindGroup* ShadowSampleGroup => _shadowSampleGroup;

    /// <summary>The shadow map and the bind groups that read and write it; the map is 1×1 until shadows are first drawn.</summary>
    private void CreateShadowResources()
    {
        BindGroupLayoutEntry* sample = stackalloc BindGroupLayoutEntry[3];
        sample[0] = new BindGroupLayoutEntry
        {
            Binding = 0,
            Visibility = ShaderStage.Fragment,
            Texture = new TextureBindingLayout { SampleType = TextureSampleType.Depth, ViewDimension = TextureViewDimension.Dimension2DArray },
        };
        sample[1] = new BindGroupLayoutEntry { Binding = 1, Visibility = ShaderStage.Fragment, Sampler = new SamplerBindingLayout { Type = SamplerBindingType.Comparison } };
        sample[2] = new BindGroupLayoutEntry { Binding = 2, Visibility = ShaderStage.Fragment, Buffer = new BufferBindingLayout { Type = BufferBindingType.Uniform } };
        var sampleDescriptor = new BindGroupLayoutDescriptor { EntryCount = 3, Entries = sample };
        _shadowSampleLayout = _api.DeviceCreateBindGroupLayout(_device.Device, &sampleDescriptor);

        var caster = new BindGroupLayoutEntry
        {
            Binding = 3,
            Visibility = ShaderStage.Vertex,
            Buffer = new BufferBindingLayout { Type = BufferBindingType.Uniform, HasDynamicOffset = true, MinBindingSize = 64 },
        };
        var casterDescriptor = new BindGroupLayoutDescriptor { EntryCount = 1, Entries = &caster };
        _casterLayout = _api.DeviceCreateBindGroupLayout(_device.Device, &casterDescriptor);
        BindGroupLayout** layouts = stackalloc BindGroupLayout*[3] { _frameLayout, _materialLayout, _casterLayout };
        var pipelineLayout = new PipelineLayoutDescriptor { BindGroupLayoutCount = 3, BindGroupLayouts = layouts };
        _casterPipelineLayout = _api.DeviceCreatePipelineLayout(_device.Device, &pipelineLayout);

        var samplerDescriptor = new SamplerDescriptor
        {
            AddressModeU = AddressMode.ClampToEdge,
            AddressModeV = AddressMode.ClampToEdge,
            AddressModeW = AddressMode.ClampToEdge,
            MagFilter = FilterMode.Linear,
            MinFilter = FilterMode.Linear,
            MipmapFilter = MipmapFilterMode.Nearest,
            Compare = CompareFunction.LessEqual,
            MaxAnisotropy = 1,
        };
        _shadowSampler = _api.DeviceCreateSampler(_device.Device, &samplerDescriptor);
        _shadowUniform = Rendering.Gpu.CreateBuffer(_device, BufferUsage.Uniform | BufferUsage.CopyDst, (ulong)sizeof(ShadowUniform), "shadow");
        _casterUniform = Rendering.Gpu.CreateBuffer(_device, BufferUsage.Uniform | BufferUsage.CopyDst, CasterStride * Cascades, "casters");
        var off = default(ShadowUniform);
        _api.QueueWriteBuffer(_device.Queue, _shadowUniform, 0, &off, (nuint)sizeof(ShadowUniform));
        CreateShadowMap(1);
    }

    private void CreateShadowMap(int size)
    {
        ReleaseShadowMap();
        var descriptor = new TextureDescriptor
        {
            Usage = TextureUsage.RenderAttachment | TextureUsage.TextureBinding,
            Dimension = TextureDimension.Dimension2D,
            Size = new Extent3D((uint)size, (uint)size, Cascades),
            Format = TextureFormat.Depth32float,
            MipLevelCount = 1,
            SampleCount = 1,
        };
        _shadowTexture = _api.DeviceCreateTexture(_device.Device, &descriptor);
        var arrayView = new TextureViewDescriptor
        {
            Format = TextureFormat.Depth32float,
            Dimension = TextureViewDimension.Dimension2DArray,
            BaseMipLevel = 0,
            MipLevelCount = 1,
            BaseArrayLayer = 0,
            ArrayLayerCount = Cascades,
            Aspect = TextureAspect.DepthOnly,
        };
        _shadowArrayView = _api.TextureCreateView(_shadowTexture, &arrayView);
        for (int c = 0; c < Cascades; c++)
        {
            var layer = arrayView with { Dimension = TextureViewDimension.Dimension2D, BaseArrayLayer = (uint)c, ArrayLayerCount = 1 };
            _shadowLayerViews[c] = (nint)_api.TextureCreateView(_shadowTexture, &layer);
        }

        BindGroupEntry* entries = stackalloc BindGroupEntry[3];
        entries[0] = new BindGroupEntry { Binding = 0, TextureView = _shadowArrayView };
        entries[1] = new BindGroupEntry { Binding = 1, Sampler = _shadowSampler };
        entries[2] = new BindGroupEntry { Binding = 2, Buffer = _shadowUniform, Size = (ulong)sizeof(ShadowUniform) };
        var group = new BindGroupDescriptor { Layout = _shadowSampleLayout, EntryCount = 3, Entries = entries };
        _shadowSampleGroup = _api.DeviceCreateBindGroup(_device.Device, &group);

        if (_casterGroup is null)
        {
            var caster = new BindGroupEntry { Binding = 3, Buffer = _casterUniform, Size = 64 };
            var casterGroup = new BindGroupDescriptor { Layout = _casterLayout, EntryCount = 1, Entries = &caster };
            _casterGroup = _api.DeviceCreateBindGroup(_device.Device, &casterGroup);
        }
    }

    private void ReleaseShadowMap()
    {
        if (_shadowSampleGroup is not null)
        {
            _api.BindGroupRelease(_shadowSampleGroup);
            _shadowSampleGroup = null;
        }

        for (int c = 0; c < Cascades; c++)
        {
            if (_shadowLayerViews[c] != 0)
            {
                _api.TextureViewRelease((TextureView*)_shadowLayerViews[c]);
                _shadowLayerViews[c] = 0;
            }
        }

        if (_shadowArrayView is not null)
        {
            _api.TextureViewRelease(_shadowArrayView);
            _shadowArrayView = null;
        }

        if (_shadowTexture is not null)
        {
            _api.TextureDestroy(_shadowTexture);
            _api.TextureRelease(_shadowTexture);
            _shadowTexture = null;
        }
    }

    private void DisposeShadows()
    {
        ReleaseShadowMap();
        if (_casterGroup is not null)
        {
            _api.BindGroupRelease(_casterGroup);
        }

        if (_shadowOpaque is not null)
        {
            _api.RenderPipelineRelease(_shadowOpaque);
            _api.RenderPipelineRelease(_shadowCutout);
        }

        Rendering.Gpu.Release(_device, _shadowUniform);
        Rendering.Gpu.Release(_device, _casterUniform);
        _api.SamplerRelease(_shadowSampler);
        _api.PipelineLayoutRelease(_casterPipelineLayout);
        _api.BindGroupLayoutRelease(_casterLayout);
        _api.BindGroupLayoutRelease(_shadowSampleLayout);
    }

    /// <summary>
    /// Fits the cascades around the view for the sun and writes their matrices. The world does
    /// not move, so a cascade's map stays good while its box still holds the view's slice: it is
    /// drawn again (and its casters culled) only when the view leaves the margin it was fitted
    /// with, the sun moves, or more models have loaded since. Returns whether shadows are on.
    /// </summary>
    private bool PrepareShadows(SceneState? state, in CameraView view, RenderSettings settings, SkyLight sky)
    {
        _shadowsThisFrame = false;
        for (int c = 0; c < Cascades; c++)
        {
            _shadowCulls[c].Ranges.Clear();
            _shadowCulls[c].VisibleCount = 0;
            _redraw[c] = false;
        }

        Vector3 sun = sky.LightDirection;
        bool on = settings.Shadows && settings.Lighting == SceneLighting.Sun && _bindless && state?.Snapshot is not null && sun.Z > 0.03f;
        var uniform = default(ShadowUniform);
        if (!on)
        {
            Array.Clear(_fitted);
        }
        else
        {
            if (_shadowTexture is null || (int)_api.TextureGetWidth(_shadowTexture) != ShadowSize)
            {
                CreateShadowMap(ShadowSize);
                Array.Clear(_fitted);
            }

            float near = view.Near;
            Matrix4x4* casters = stackalloc Matrix4x4[Cascades * (CasterStride / 64)];
            int residents = state!.ResidentCount;
            for (int c = 0; c < Cascades; c++)
            {
                (Vector3 center, float radius) = SliceSphere(view, near, CascadeEnds[c]);
                near = CascadeEnds[c];
                Fitted old = _fitted[c];
                bool contained = old.Radius > 0 && Vector3.Distance(center, old.Center) + radius <= old.Radius;
                bool sunMoved = Vector3.Dot(old.Sun, sun) < 0.99998f;
                bool loaded = old.Residents != residents && _frame - old.Frame >= RefreshFrames;
                if (contained && !sunMoved && !loaded)
                {
                    casters[c * (CasterStride / 64)] = old.ViewProjection;
                    continue;
                }

                // Fitted wider than needed, so a little movement keeps the map good.
                (Matrix4x4 lightView, Matrix4x4 projection, float texel) = FitCascade(center, radius * FitMargin, sun);
                _fitted[c] = new Fitted(lightView * projection, center, radius * FitMargin, sun, texel, residents, _frame);
                casters[c * (CasterStride / 64)] = _fitted[c].ViewProjection;
                _redraw[c] = true;

                // Culled with the light's box, but levels of detail chosen as the camera sees them.
                var cascadeView = view with { View = lightView, Projection = projection };
                float minAngular = MathF.Max(MinCasterSize[c], settings.MinPixels / 2 / view.PixelsPerUnitAtOne(1080));
                state.CullShadows(cascadeView, settings, _shadowCulls[c], minAngular);
            }

            _api.QueueWriteBuffer(_device.Queue, _casterUniform, 0, casters, CasterStride * Cascades);
            uniform = new ShadowUniform
            {
                Cascade0 = _fitted[0].ViewProjection,
                Cascade1 = _fitted[1].ViewProjection,
                Cascade2 = _fitted[2].ViewProjection,
                Ends = new Vector4(CascadeEnds[0], CascadeEnds[1], CascadeEnds[2], FadeFrom),
                Texels = new Vector4(_fitted[0].Texel, _fitted[1].Texel, _fitted[2].Texel, 1),
                Params = new Vector4(0.0004f, 0.6f / ShadowSize, 0, 0),
            };
            _shadowsThisFrame = true;
        }

        _api.QueueWriteBuffer(_device.Queue, _shadowUniform, 0, &uniform, (nuint)sizeof(ShadowUniform));
        return on;
    }

    /// <summary>The bounding sphere of the camera's view between two distances.</summary>
    private static (Vector3 Center, float Radius) SliceSphere(in CameraView view, float near, float far)
    {
        float tan = MathF.Tan(view.FieldOfView / 2);
        float diagonal = tan * MathF.Sqrt(1 + (view.Aspect * view.Aspect));
        float half = (far - near) / 2;
        float radius = MathF.Sqrt((half * half) + ((far * diagonal) * (far * diagonal)));
        return (view.Eye + (view.Forward * ((near + far) / 2)), radius);
    }

    /// <summary>
    /// An orthographic view from the sun around a sphere, moved in whole texels so the shadows do
    /// not crawl when it is fitted again.
    /// </summary>
    private static (Matrix4x4 View, Matrix4x4 Projection, float Texel) FitCascade(Vector3 center, float radius, Vector3 sun)
    {
        radius = MathF.Ceiling(radius);
        Vector3 up = MathF.Abs(sun.Z) > 0.98f ? Vector3.UnitY : Vector3.UnitZ;
        Matrix4x4 rotation = Matrix4x4.CreateLookAt(Vector3.Zero, -sun, up);
        float texel = 2 * radius / ShadowSize;
        Vector3 local = Vector3.Transform(center, rotation);
        local = new Vector3(MathF.Floor(local.X / texel) * texel, MathF.Floor(local.Y / texel) * texel, local.Z);
        Matrix4x4.Invert(rotation, out Matrix4x4 inverse);
        Vector3 snapped = Vector3.Transform(local, inverse);

        // Reaches far back towards the sun for tall casters (towers, hills) outside the slice.
        const float Behind = 600;
        Matrix4x4 lightView = Matrix4x4.CreateLookAt(snapped + (sun * (radius + Behind)), snapped, up);
        Matrix4x4 projection = Matrix4x4.CreateOrthographicOffCenter(-radius, radius, -radius, radius, 0, (2 * radius) + Behind);
        return (lightView, projection, texel);
    }

    /// <summary>A cascade as it was last drawn: its matrix, the sphere it covers, and what it was drawn for.</summary>
    private readonly record struct Fitted(Matrix4x4 ViewProjection, Vector3 Center, float Radius, Vector3 Sun, float Texel, int Residents, long Frame);

    /// <summary>Each cascade's casters as draws: opaque parts depth only, cut-outs with their alpha.</summary>
    private void SortShadowPasses(SceneState state)
    {
        for (int c = 0; c < Cascades; c++)
        {
            _shadowPasses[c][0].Clear();
            _shadowPasses[c][1].Clear();
            if (!_shadowsThisFrame)
            {
                continue;
            }

            foreach (DrawRange range in _shadowCulls[c].Ranges)
            {
                Resident resident = state.ResidentAt(range.Archetype);
                foreach (MeshPart part in resident.Mesh.Lods[range.Lod].Parts)
                {
                    GpuMaterial material = resident.MaterialFor(part);
                    if (material.Desc.Alpha is MaterialAlpha.Opaque or MaterialAlpha.Cutout)
                    {
                        _shadowPasses[c][material.Desc.Alpha == MaterialAlpha.Cutout ? 1 : 0].Add(new DrawItem(resident, part, material, range, range.First));
                    }
                }
            }
        }
    }

    /// <summary>The draw lists whose entries go into the visible buffer after the main passes'.</summary>
    private IEnumerable<(List<DrawItem> Items, CullResult Cull)> ShadowLists()
    {
        for (int c = 0; c < Cascades; c++)
        {
            yield return (_shadowPasses[c][0], _shadowCulls[c]);
            yield return (_shadowPasses[c][1], _shadowCulls[c]);
        }
    }

    /// <summary>Draws each cascade's casters into its layer of the shadow map.</summary>
    private int EncodeShadows(CommandEncoder* encoder, SceneState state)
    {
        _shadowDraws = 0;
        if (!_shadowsThisFrame || _cull.VisibleCount == 0 || state.FrameGroup is null || state.TableGroup is null)
        {
            return 0;
        }

        EnsureShadowPipelines();
        for (int c = 0; c < Cascades; c++)
        {
            if (!_redraw[c])
            {
                continue; // its map is still good
            }

            var depth = new RenderPassDepthStencilAttachment
            {
                View = (TextureView*)_shadowLayerViews[c],
                DepthLoadOp = LoadOp.Clear,
                DepthStoreOp = StoreOp.Store,
                DepthClearValue = 1,
            };
            var descriptor = new RenderPassDescriptor { ColorAttachmentCount = 0, DepthStencilAttachment = &depth };
            RenderPassEncoder* pass = _api.CommandEncoderBeginRenderPass(encoder, &descriptor);
            _api.RenderPassEncoderSetBindGroup(pass, 0, state.FrameGroup, 0, null);
            _api.RenderPassEncoderSetBindGroup(pass, 1, state.TableGroup, 0, null);
            uint offset = (uint)(c * CasterStride);
            _api.RenderPassEncoderSetBindGroup(pass, 2, _casterGroup, 1, &offset);
            if (_shadowPasses[c][0].Count > 0)
            {
                _api.RenderPassEncoderSetPipeline(pass, _shadowOpaque);
                _shadowDraws += DrawItems(pass, _shadowPasses[c][0], edges: false);
            }

            if (_shadowPasses[c][1].Count > 0)
            {
                _api.RenderPassEncoderSetPipeline(pass, _shadowCutout);
                _shadowDraws += DrawItems(pass, _shadowPasses[c][1], edges: false);
            }

            _api.RenderPassEncoderEnd(pass);
            _api.RenderPassEncoderRelease(pass);
        }

        return _shadowDraws;
    }

    private void EnsureShadowPipelines()
    {
        if (_shadowOpaque is not null)
        {
            return;
        }

        VertexAttribute* attributes = stackalloc VertexAttribute[4];
        VertexBufferLayout vertexLayout = MeshVertexLayout(attributes);
        _shadowOpaque = Create(null, &vertexLayout);
        _shadowCutout = Create("fs_shadow_cutout", &vertexLayout);

        RenderPipeline* Create(string? fragmentEntry, VertexBufferLayout* vertices)
        {
            nint vs = Marshal.StringToCoTaskMemUTF8("vs_shadow"), fs = fragmentEntry is null ? 0 : Marshal.StringToCoTaskMemUTF8(fragmentEntry);
            try
            {
                var fragment = new FragmentState { Module = _shader, EntryPoint = (byte*)fs, TargetCount = 0, Targets = null };
                var depthStencil = new DepthStencilState
                {
                    Format = TextureFormat.Depth32float,
                    DepthWriteEnabled = true,
                    DepthCompare = CompareFunction.Less,
                    StencilFront = new StencilFaceState { Compare = CompareFunction.Always },
                    StencilBack = new StencilFaceState { Compare = CompareFunction.Always },
                    DepthBias = 2,
                    DepthBiasSlopeScale = 2.5f,
                };
                var descriptor = new RenderPipelineDescriptor
                {
                    Layout = _casterPipelineLayout,
                    Vertex = new VertexState { Module = _shader, EntryPoint = (byte*)vs, BufferCount = 1, Buffers = vertices },
                    Primitive = new PrimitiveState { Topology = PrimitiveTopology.TriangleList, FrontFace = FrontFace.Ccw, CullMode = CullMode.None },
                    DepthStencil = &depthStencil,
                    Multisample = new MultisampleState { Count = 1, Mask = uint.MaxValue },
                    Fragment = fragmentEntry is null ? null : &fragment,
                };
                return _api.DeviceCreateRenderPipeline(_device.Device, &descriptor);
            }
            finally
            {
                Marshal.FreeCoTaskMem(vs);
                if (fs != 0)
                {
                    Marshal.FreeCoTaskMem(fs);
                }
            }
        }
    }

    /// <summary>The shader's <c>Shadow</c>, field for field.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ShadowUniform
    {
        public Matrix4x4 Cascade0;
        public Matrix4x4 Cascade1;
        public Matrix4x4 Cascade2;
        public Vector4 Ends;
        public Vector4 Texels;
        public Vector4 Params;
    }
}

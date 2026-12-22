using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Silk.NET.WebGPU;
using Silk.NET.WebGPU.Extensions.WGPU;

namespace Angel9.Render.Gpu;

/// <summary>
/// Which graphics API wgpu runs on: Vulkan (Windows, Linux) or Metal (macOS).
/// D3D12 is left out on purpose: the wgpu-native build in Silk.NET.WebGPU.Native.WGPU 2.23
/// crashed the process (access violation) compiling any shader for D3D12 on the test PC
/// (2026-11-27), and a crash in native code cannot be caught. Windows without Vulkan falls
/// back to the software renderer.
/// </summary>
public enum GpuBackend
{
    /// <summary>Vulkan or Metal, whichever the platform has.</summary>
    Auto,
    Vulkan,
    Metal,
}

/// <summary>What the chosen GPU is and can do, for the status line and the benchmark report.</summary>
public sealed record GpuAdapterInfo(string Name, string Backend, string Type, string Driver)
{
    public override string ToString() => $"{Name} ({Backend})";
}

/// <summary>
/// One WebGPU device on the best GPU, shared by every view. wgpu objects may be used from any
/// thread, so views render on their own threads. Validation errors are collected rather than
/// thrown: wgpu reports them through a callback after the call that caused them.
/// </summary>
public sealed unsafe class GpuDevice : IDisposable
{
    private static readonly Lazy<(WebGPU? Api, Wgpu? Native, string? Problem)> Library = new(LoadLibrary);
    private static readonly ConcurrentDictionary<nint, GpuDevice> Live = new();

    private readonly ConcurrentQueue<string> _errors = new();
    private int _disposed;

    private GpuDevice(WebGPU api, Wgpu native, Instance* instance, Adapter* adapter, Device* device, GpuAdapterInfo info, FeatureName[] features, Limits limits)
    {
        Api = api;
        Native = native;
        Instance = instance;
        Adapter = adapter;
        Device = device;
        Queue = api.DeviceGetQueue(device);
        Info = info;
        SupportsBc = features.Contains(FeatureName.TextureCompressionBC);
        SupportsIndirectFirstInstance = features.Contains(FeatureName.IndirectFirstInstance);
        SupportsTimestamps = features.Contains(FeatureName.TimestampQuery);
        Limits = limits;
        BindlessTextures = features.Contains((FeatureName)NativeFeature.TextureBindingArray) && features.Contains((FeatureName)NativeFeature.SampledTextureAndStorageBufferArrayNonUniformIndexing)
            ? (int)Math.Min(limits.MaxSampledTexturesPerShaderStage > 8 ? limits.MaxSampledTexturesPerShaderStage - 8 : 0, MaxBindlessTextures)
            : 0;
    }

    /// <summary>The most textures one binding array holds; more than a world view keeps at once.</summary>
    public const int MaxBindlessTextures = 16384;

    /// <summary>
    /// How many textures one binding array may hold (wgpu-native's texture binding arrays with
    /// non-uniform indexing), or 0 where the GPU lacks them. With them, a scene binds every
    /// texture once and each draw picks its material by index, instead of one bind group per
    /// material: far fewer state changes for a world of thousands of models.
    /// </summary>
    public int BindlessTextures { get; }

    /// <summary>Texture binding arrays can be used (<see cref="BindlessTextures"/> is big enough); <c>ANGEL9_BINDLESS=0</c> turns them off.</summary>
    public bool SupportsBindless => BindlessTextures >= 1024 && Environment.GetEnvironmentVariable("ANGEL9_BINDLESS") != "0";

    public WebGPU Api { get; }

    /// <summary>wgpu-native's own extensions (polling, multi-draw).</summary>
    public Wgpu Native { get; }

    public Instance* Instance { get; }

    public Adapter* Adapter { get; }

    public Device* Device { get; }

    public Queue* Queue { get; }

    public GpuAdapterInfo Info { get; }

    /// <summary>BC1–BC7 textures can be uploaded as stored, without decoding them on the CPU.</summary>
    public bool SupportsBc { get; }

    public bool SupportsIndirectFirstInstance { get; }

    public bool SupportsTimestamps { get; }

    public Limits Limits { get; }

    /// <summary>Set once the device is gone (driver reset, GPU removed); views then fall back to the software renderer.</summary>
    public bool IsLost { get; private set; }

    public string? LostReason { get; private set; }

    /// <summary>Raised on whatever thread wgpu reports from.</summary>
    public event Action<string>? Lost;

    /// <summary>The library could not be loaded at all, if that is why no device can be made.</summary>
    public static string? LibraryProblem => Library.Value.Problem;

    /// <summary>
    /// Opens the most capable GPU. Returns null with a reason if there is none, if wgpu-native is
    /// missing for this platform, or if <c>ANGEL9_RENDERER=software</c> asks for the CPU renderer.
    /// The backend can be forced with <c>ANGEL9_GPU_BACKEND=vulkan|metal</c>.
    /// </summary>
    public static GpuDevice? TryCreate(out string problem, GpuBackend backend = GpuBackend.Auto)
    {
        if (string.Equals(Environment.GetEnvironmentVariable("ANGEL9_RENDERER"), "software", StringComparison.OrdinalIgnoreCase))
        {
            problem = "The software renderer was chosen with ANGEL9_RENDERER=software.";
            return null;
        }

        if (backend == GpuBackend.Auto && Enum.TryParse(Environment.GetEnvironmentVariable("ANGEL9_GPU_BACKEND"), ignoreCase: true, out GpuBackend chosen))
        {
            backend = chosen;
        }

        (WebGPU? api, Wgpu? native, string? libraryProblem) = Library.Value;
        if (api is null || native is null)
        {
            problem = libraryProblem ?? "wgpu-native could not be loaded.";
            return null;
        }

        try
        {
            return Create(api, native, backend, out problem);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or InvalidOperationException)
        {
            problem = $"The GPU could not be opened: {ex.Message}";
            return null;
        }
    }

    /// <summary>Takes the validation errors reported since the last call.</summary>
    public IReadOnlyList<string> TakeErrors()
    {
        var list = new List<string>();
        while (_errors.TryDequeue(out string? error))
        {
            list.Add(error);
        }

        return list;
    }

    /// <summary>Lets wgpu run callbacks (buffer maps); with <paramref name="wait"/> it blocks until submitted work is done.</summary>
    public void Poll(bool wait) => Native.DevicePoll(Device, wait, null);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Live.TryRemove((nint)Device, out _);
        Api.QueueRelease(Queue);
        Api.DeviceRelease(Device);
        Api.AdapterRelease(Adapter);
        Api.InstanceRelease(Instance);
    }

    private static (WebGPU?, Wgpu?, string?) LoadLibrary()
    {
        try
        {
            WebGPU api = WebGPU.GetApi();
            if (!api.TryGetDeviceExtension(null, out Wgpu native))
            {
                return (null, null, "wgpu-native's extensions are missing.");
            }

            return (api, native, null);
        }
        catch (Exception ex) when (ex is DllNotFoundException or FileNotFoundException or PlatformNotSupportedException or EntryPointNotFoundException or BadImageFormatException)
        {
            return (null, null, $"wgpu-native could not be loaded: {ex.Message}");
        }
    }

    private static GpuDevice? Create(WebGPU api, Wgpu native, GpuBackend backend, out string problem)
    {
        var extras = new InstanceExtras
        {
            Chain = new ChainedStruct { SType = (SType)NativeSType.STypeInstanceExtras },
            Backends = backend switch
            {
                GpuBackend.Vulkan => InstanceBackend.Vulkan,
                GpuBackend.Metal => InstanceBackend.Metal,
                _ => InstanceBackend.Vulkan | InstanceBackend.Metal,
            },
        };
        var instanceDescriptor = new InstanceDescriptor { NextInChain = (ChainedStruct*)&extras };
        Instance* instance = api.CreateInstance(&instanceDescriptor);
        if (instance is null)
        {
            problem = "WebGPU could not start.";
            return null;
        }

        var request = new AdapterRequest();
        var options = new RequestAdapterOptions { PowerPreference = PowerPreference.HighPerformance };
        api.InstanceRequestAdapter(instance, &options, new PfnRequestAdapterCallback(&OnAdapter), &request);
        if (request.Adapter is null)
        {
            api.InstanceRelease(instance);
            problem = "No GPU adapter supports WebGPU here" + (_requestMessage is { } m ? $": {m}" : ".");
            return null;
        }

        Adapter* adapter = request.Adapter;
        GpuAdapterInfo info = Describe(api, adapter);

        // Ask for the optional features this renderer uses, where the adapter has them.
        nuint count = api.AdapterEnumerateFeatures(adapter, null);
        var available = new FeatureName[(int)count];
        fixed (FeatureName* list = available)
        {
            api.AdapterEnumerateFeatures(adapter, list);
        }

        FeatureName[] wanted = [.. new[]
        {
            FeatureName.TextureCompressionBC,
            FeatureName.IndirectFirstInstance,
            FeatureName.TimestampQuery,
            (FeatureName)NativeFeature.TextureBindingArray,
            (FeatureName)NativeFeature.SampledTextureAndStorageBufferArrayNonUniformIndexing,
        }.Where(available.Contains)];
        SupportedLimits supported = default;
        api.AdapterGetLimits(adapter, &supported);

        // Take the adapter's own limits, so large world buffers are not held to the WebGPU defaults.
        var required = new RequiredLimits { Limits = supported.Limits };
        var deviceRequest = new DeviceRequest();
        fixed (FeatureName* features = wanted)
        {
            var descriptor = new DeviceDescriptor
            {
                RequiredFeatureCount = (nuint)wanted.Length,
                RequiredFeatures = features,
                RequiredLimits = &required,
                DeviceLostCallback = new PfnDeviceLostCallback(&OnDeviceLost),
            };
            api.AdapterRequestDevice(adapter, &descriptor, new PfnRequestDeviceCallback(&OnDevice), &deviceRequest);
        }

        if (deviceRequest.Device is null)
        {
            api.AdapterRelease(adapter);
            api.InstanceRelease(instance);
            problem = $"The GPU ({info.Name}) refused a device" + (_requestMessage is { } m ? $": {m}" : ".");
            return null;
        }

        var device = new GpuDevice(api, native, instance, adapter, deviceRequest.Device, info, wanted, supported.Limits);
        Live[(nint)deviceRequest.Device] = device;
        api.DeviceSetUncapturedErrorCallback(deviceRequest.Device, new PfnErrorCallback(&OnError), deviceRequest.Device);
        problem = string.Empty;
        return device;
    }

    private static GpuAdapterInfo Describe(WebGPU api, Adapter* adapter)
    {
        AdapterProperties properties = default;
        api.AdapterGetProperties(adapter, &properties);
        string name = Text(properties.Name) ?? "GPU";
        string driver = Text(properties.DriverDescription) ?? string.Empty;
        string backend = properties.BackendType switch
        {
            BackendType.D3D12 => "D3D12",
            BackendType.D3D11 => "D3D11",
            BackendType.Vulkan => "Vulkan",
            BackendType.Metal => "Metal",
            BackendType.OpenGL => "OpenGL",
            BackendType.OpenGles => "OpenGL ES",
            _ => properties.BackendType.ToString(),
        };
        string type = properties.AdapterType switch
        {
            AdapterType.DiscreteGpu => "discrete",
            AdapterType.IntegratedGpu => "integrated",
            AdapterType.Cpu => "software",
            _ => "unknown",
        };
        return new GpuAdapterInfo(name.Trim(), backend, type, driver.Trim());
    }

    internal static string? Text(byte* text) => text is null ? null : Marshal.PtrToStringUTF8((nint)text);

    // wgpu-native answers adapter and device requests during the call, on the calling thread.
    [ThreadStatic]
    private static string? _requestMessage;

    private struct AdapterRequest
    {
        public Adapter* Adapter;
    }

    private struct DeviceRequest
    {
        public Device* Device;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnAdapter(RequestAdapterStatus status, Adapter* adapter, byte* message, void* user)
    {
        var request = (AdapterRequest*)user;
        request->Adapter = status == RequestAdapterStatus.Success ? adapter : null;
        _requestMessage = Text(message);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDevice(RequestDeviceStatus status, Device* device, byte* message, void* user)
    {
        var request = (DeviceRequest*)user;
        request->Device = status == RequestDeviceStatus.Success ? device : null;
        _requestMessage = Text(message);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnError(ErrorType type, byte* message, void* user)
    {
        if (Live.TryGetValue((nint)user, out GpuDevice? device))
        {
            string text = $"{type}: {Text(message)}";
            device._errors.Enqueue(text);
            while (device._errors.Count > 64 && device._errors.TryDequeue(out _))
            {
            }

            if (type is ErrorType.DeviceLost or ErrorType.OutOfMemory)
            {
                device.MarkLost(text);
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDeviceLost(DeviceLostReason reason, byte* message, void* user)
    {
        if (reason == DeviceLostReason.Destroyed)
        {
            return; // our own release
        }

        string text = Text(message) ?? reason.ToString();
        foreach (GpuDevice device in Live.Values)
        {
            device.MarkLost(text);
        }
    }

    private void MarkLost(string reason)
    {
        if (IsLost)
        {
            return;
        }

        IsLost = true;
        LostReason = reason;
        Lost?.Invoke(reason);
    }
}

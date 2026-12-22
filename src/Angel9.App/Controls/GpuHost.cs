using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Platform;
using Angel9.Render.Gpu;

namespace Angel9.App.Controls;

/// <summary>
/// A native child window for the GPU to draw into. On Windows it lets the mouse through to the
/// Avalonia window beneath, so the control around it gets pointer input as usual. The window is made
/// when the control is shown and destroyed when it is removed; the owner hears of both, and
/// must stop drawing before <see cref="WindowDestroying"/> returns.
/// </summary>
/// <remarks>Windows is tested. The macOS (CAMetalLayer) and X11 paths are written to the platforms' documentation but not tested.</remarks>
internal sealed unsafe partial class GpuHost : NativeControlHost
{
    private nint _display;

    public event Action<NativeWindow>? WindowCreated;

    public event Action? WindowDestroying;

    public NativeWindow? Window { get; private set; }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        IPlatformHandle handle;
        if (OperatingSystem.IsWindows())
        {
            handle = new PlatformHandle(Win32.CreateChild(parent.Handle), "HWND");
            Window = new NativeWindow(NativeWindowKind.Win32, handle.Handle);
        }
        else if (OperatingSystem.IsMacOS())
        {
            handle = base.CreateNativeControlCore(parent);
            Window = new NativeWindow(NativeWindowKind.MetalLayer, MacOS.AttachMetalLayer(handle.Handle));
        }
        else
        {
            handle = base.CreateNativeControlCore(parent);
            if (_display == 0)
            {
                _display = X11.XOpenDisplay(0);
            }

            Window = new NativeWindow(NativeWindowKind.Xlib, handle.Handle, _display);
        }

        WindowCreated?.Invoke(Window.Value);
        return handle;
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        WindowDestroying?.Invoke();
        Window = null;
        if (OperatingSystem.IsWindows())
        {
            Win32.DestroyWindow(control.Handle);
        }
        else
        {
            base.DestroyNativeControlCore(control);
        }
    }

    private static partial class Win32
    {
        private const uint ChildStyle = 0x40000000 | 0x10000000 | 0x04000000 | 0x02000000; // WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS | WS_CLIPCHILDREN
        private const uint WmNcHitTest = 0x0084;
        private const uint WmEraseBackground = 0x0014;
        private const nint HitTransparent = -1;
        private static readonly Lazy<nint> ClassName = new(Register);

        public static nint CreateChild(nint parent)
        {
            nint window = CreateWindowExW(0, ClassName.Value, "Angel9 GPU view", ChildStyle, 0, 0, 1, 1, parent, 0, GetModuleHandleW(null), 0);
            if (window == 0)
            {
                throw new InvalidOperationException($"The GPU view's window could not be made (error {Marshal.GetLastPInvokeError()}).");
            }

            // Windows routes the mouse past disabled windows to the first enabled one beneath:
            // with this window and Avalonia's holder window around it disabled, that is the
            // Avalonia window, and the control around this one gets pointer input as usual.
            EnableWindow(window, false);
            EnableWindow(parent, false);
            return window;
        }

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool EnableWindow(nint window, [MarshalAs(UnmanagedType.Bool)] bool enable);

        [LibraryImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool DestroyWindow(nint window);

        private static nint Register()
        {
            nint name = Marshal.StringToHGlobalUni("Angel9GpuView");
            var windowClass = new WindowClass
            {
                Size = (uint)sizeof(WindowClass),
                Style = 0x0020, // CS_OWNDC
                Procedure = &Procedure,
                Instance = GetModuleHandleW(null),
                ClassName = name,
            };
            ushort atom = RegisterClassExW(&windowClass);
            return atom != 0 ? (nint)atom : throw new InvalidOperationException($"The GPU view's window class could not be registered (error {Marshal.GetLastPInvokeError()}).");
        }

        // Hit tests say "transparent", so mouse input goes to the Avalonia window underneath,
        // and the GPU covers the whole client area, so there is nothing to erase.
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static nint Procedure(nint window, uint message, nint wParam, nint lParam) => message switch
        {
            WmNcHitTest => HitTransparent,
            WmEraseBackground => 1,
            _ => DefWindowProcW(window, message, wParam, lParam),
        };

        [StructLayout(LayoutKind.Sequential)]
        private struct WindowClass
        {
            public uint Size;
            public uint Style;
            public delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nint> Procedure;
            public int ClassExtra;
            public int WindowExtra;
            public nint Instance;
            public nint Icon;
            public nint Cursor;
            public nint Background;
            public nint MenuName;
            public nint ClassName;
            public nint SmallIcon;
        }

        [LibraryImport("user32.dll", SetLastError = true)]
        private static partial ushort RegisterClassExW(WindowClass* windowClass);

        [LibraryImport("user32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        private static partial nint CreateWindowExW(uint exStyle, nint className, string windowName, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

        [LibraryImport("user32.dll")]
        private static partial nint DefWindowProcW(nint window, uint message, nint wParam, nint lParam);

        [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
        private static partial nint GetModuleHandleW(string? name);
    }

    /// <summary>Puts a CAMetalLayer on Avalonia's child NSView and returns it.</summary>
    private static partial class MacOS
    {
        private const string ObjC = "/usr/lib/libobjc.A.dylib";

        public static nint AttachMetalLayer(nint view)
        {
            nint layer = Send(GetClass("CAMetalLayer"), Selector("layer"));
            SendBool(view, Selector("setWantsLayer:"), true);
            Send(view, Selector("setLayer:"), layer);
            return layer;
        }

        [LibraryImport(ObjC, EntryPoint = "objc_getClass", StringMarshalling = StringMarshalling.Utf8)]
        private static partial nint GetClass(string name);

        [LibraryImport(ObjC, EntryPoint = "sel_registerName", StringMarshalling = StringMarshalling.Utf8)]
        private static partial nint Selector(string name);

        [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
        private static partial nint Send(nint receiver, nint selector);

        [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
        private static partial nint Send(nint receiver, nint selector, nint argument);

        [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
        private static partial void SendBool(nint receiver, nint selector, [MarshalAs(UnmanagedType.U1)] bool argument);
    }

    private static partial class X11
    {
        [LibraryImport("libX11.so.6")]
        public static partial nint XOpenDisplay(nint name);
    }
}

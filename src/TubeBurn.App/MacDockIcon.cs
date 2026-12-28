using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Platform;

namespace TubeBurn.App;

/// <summary>Shows TubeBurn's icon in the Dock, which only app bundles get by themselves.</summary>
[SupportedOSPlatform("macos")]
internal static partial class MacDockIcon
{
    private const string ObjC = "/usr/lib/libobjc.dylib";

    public static void Set()
    {
        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://TubeBurn.App/Assets/dock-512.png"));
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            var bytes = memory.ToArray();

            var data = Send(GetClass("NSData"), Selector("dataWithBytes:length:"), bytes, bytes.Length);
            var image = Send(Send(GetClass("NSImage"), Selector("alloc")), Selector("initWithData:"), data);
            if (image == 0)
                return;
            SendVoid(Send(GetClass("NSApplication"), Selector("sharedApplication")), Selector("setApplicationIconImage:"), image);
            SendVoid(image, Selector("release"));
        }
        catch (Exception ex)
        {
            AppLog.Warn($"The Dock icon could not be set: {ex.Message}");
        }
    }

    [LibraryImport(ObjC, EntryPoint = "objc_getClass", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint GetClass(string name);

    [LibraryImport(ObjC, EntryPoint = "sel_registerName", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint Selector(string name);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial nint Send(nint target, nint selector);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial nint Send(nint target, nint selector, nint argument);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial nint Send(nint target, nint selector, byte[] bytes, nint length);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial void SendVoid(nint target, nint selector);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial void SendVoid(nint target, nint selector, nint argument);
}

using System;
using System.Runtime.InteropServices;

namespace Carina.PixelViewer.Native;

/// <summary>
/// Native functions and types for macOS.
/// </summary>
static class MacOS
{
    public const string FoundationLib = "/System/Library/Frameworks/Foundation.framework/Foundation";
    public const int W_OK = 2;
    public const int X_OK = 1;


    // Constants.
    const string ObjCLib = "/usr/lib/libobjc.dylib";
    const string SystemLib = "/usr/lib/libSystem.dylib";


    [DllImport(SystemLib, SetLastError = true)]
    public static extern int access(string path, int mode);


    [DllImport(ObjCLib)]
    public static extern void objc_autoreleasePoolPop(IntPtr pool);


    [DllImport(ObjCLib)]
    public static extern IntPtr objc_autoreleasePoolPush();


    [DllImport(ObjCLib)]
    public static extern IntPtr objc_getClass(string name);


    [DllImport(ObjCLib)]
    public static extern IntPtr objc_msgSend(IntPtr self, IntPtr op);


    [DllImport(ObjCLib)]
    public static extern IntPtr objc_msgSend(IntPtr self, IntPtr op, IntPtr arg1);


    [DllImport(ObjCLib)]
    public static extern IntPtr objc_msgSend(IntPtr self, IntPtr op, [MarshalAs(UnmanagedType.LPUTF8Str)] string arg1);


    [DllImport(ObjCLib)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool objc_msgSend(IntPtr self, IntPtr op, IntPtr arg1, IntPtr arg2, out IntPtr arg3);


    [DllImport(ObjCLib)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool objc_msgSend(IntPtr self, IntPtr op, out IntPtr arg1, IntPtr arg2, out IntPtr arg3);


    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool objc_msgSendBool(IntPtr self, IntPtr op);


    [DllImport(ObjCLib)]
    public static extern IntPtr sel_registerName(string name);
}

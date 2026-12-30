using System.Runtime.InteropServices;

namespace Carina.PixelViewer.Native;

/// <summary>
/// Native functions and types for Linux.
/// </summary>
static class Linux
{
    public const int W_OK = 2;
    public const int X_OK = 1;


    // Constants.
    const string LibC = "libc";


    [DllImport(LibC, SetLastError = true)]
    public static extern int access(string pathname, int mode);
}

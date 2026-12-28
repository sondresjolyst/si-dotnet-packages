using System.Runtime.InteropServices;

namespace SjolystInnovation.AppKit.Storage.Images;

/// <summary>
/// Hands the native memory that SkiaSharp's decoders and encoders freed back to the system. On Linux, glibc
/// keeps freed memory in per-thread arenas, so a decode on one thread cannot use what a decode on another
/// thread freed, and the process grows by each. Elsewhere, and with a C library other than glibc,
/// such as musl on Alpine, it does nothing.
/// </summary>
internal static partial class NativeHeap
{
    private static int _unavailable = OperatingSystem.IsLinux() ? 0 : 1;

    /// <summary>Trims the native heap.</summary>
    /// <returns>Why the trim stopped working, the one time it does, or <c>null</c>.</returns>
    public static string? Trim()
    {
        if (Volatile.Read(ref _unavailable) != 0)
            return null;
        try
        {
            _ = MallocTrim(0);
            return null;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            return Interlocked.Exchange(ref _unavailable, 1) == 0 ? ex.Message : null;
        }
    }

    [DllImport("libc", EntryPoint = "malloc_trim", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int MallocTrim(nuint pad);
}

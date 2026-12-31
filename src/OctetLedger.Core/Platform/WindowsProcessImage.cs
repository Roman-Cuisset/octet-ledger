using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace OctetLedger.Core;

[SupportedOSPlatform("windows")]
internal static class WindowsProcessImage
{
    internal static string? ReadPath(Process process)
    {
        // The image path is available before the user-mode loader publishes its first module.
        var buffer = new char[32_768];
        var length = buffer.Length;
        return QueryFullProcessImageName(process.SafeHandle, 0, buffer, ref length)
            ? new string(buffer, 0, length)
            : null;
    }

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags,
        [Out] char[] executable, ref int length);
}

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;

namespace OctetLedger.Core;

[SupportedOSPlatform("windows")]
internal static class WindowsEtwOwnership
{
    private const uint Query = 0;
    private const uint Stop = 1;
    private const uint InstanceNotFound = 4201;
    private const uint RealtimeSystemLogger = 0x02000100;

    internal static string SessionName(int pid, Guid id) => $"OctetLedger-Applications-{pid}-{id:N}";

    internal static void Recover(string path)
    {
        if (!File.Exists(path)) return;
        if (new FileInfo(path).Length > 4096)
            throw new InvalidDataException("The previous ETW ownership record is invalid.");
        Receipt? receipt;
        try { receipt = JsonSerializer.Deserialize<Receipt>(File.ReadAllText(path)); }
        catch (JsonException exception) { throw new InvalidDataException("The previous ETW ownership record is invalid.", exception); }
        if (receipt is null || receipt.Pid <= 0 || receipt.StartedUtcTicks <= 0 || receipt.Id == Guid.Empty ||
            receipt.Session is not { Handle: not 0 })
            throw new InvalidDataException("The previous ETW ownership record is invalid.");

        var name = SessionName(receipt.Pid, receipt.Id);
        var current = GetSession(name);
        if (current is null)
        {
            File.Delete(path);
            return;
        }
        if (current != receipt.Session)
            throw new InvalidOperationException("The previous ETW session identity no longer matches. No session was stopped.");

        try
        {
            using var owner = Process.GetProcessById(receipt.Pid);
            if (!owner.HasExited && owner.StartTime.ToUniversalTime().Ticks == receipt.StartedUtcTicks)
                throw new InvalidOperationException("The previous ETW capture process is still running.");
        }
        catch (ArgumentException) { /* The previous PID no longer exists. */ }

        // Stop by the native handle as well as the exact recorded name after rechecking both.
        if (GetSession(name) != receipt.Session)
            throw new InvalidOperationException("The previous ETW session changed during recovery. No session was stopped.");
        var (error, _) = Control(receipt.Session.Handle, name, Stop);
        if (error != 0 && error != InstanceNotFound) throw new Win32Exception((int)error);
        File.Delete(path);
    }

    internal static void Remember(string path, Guid id)
    {
        using var process = Process.GetCurrentProcess();
        var session = GetSession(SessionName(process.Id, id));
        if (session is null || session.Handle == 0 || (session.Mode & RealtimeSystemLogger) != RealtimeSystemLogger)
            throw new InvalidOperationException("Could not establish ownership of the new ETW capture.");
        var receipt = new Receipt(process.Id, process.StartTime.ToUniversalTime().Ticks, id, session);
        var temporary = path + "." + id.ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(receipt));
            File.Move(temporary, path);
        }
        finally { File.Delete(temporary); }
    }

    internal static void ForgetAfterStop(string path, Guid id)
    {
        if (!File.Exists(path)) return;
        try
        {
            if (GetSession(SessionName(Environment.ProcessId, id)) is null) File.Delete(path);
        }
        catch (Exception exception) when (exception is Win32Exception or IOException or UnauthorizedAccessException)
        {
            // Keep the receipt when we cannot confirm the stop. The next capture can recheck it.
        }
    }

    private static SessionIdentity? GetSession(string name)
    {
        var (error, properties) = Control(0, name, Query);
        if (error == InstanceNotFound) return null;
        if (error != 0) throw new Win32Exception((int)error);
        return new SessionIdentity(properties.Header.HistoricalContext, properties.Header.Guid, properties.Mode, properties.EnableFlags);
    }

    private static (uint Error, EventTraceProperties Properties) Control(ulong handle, string name, uint operation)
    {
        var headerSize = Marshal.SizeOf<EventTraceProperties>();
        const int nameBytes = 2048;
        var size = headerSize + 2 * nameBytes;
        var pointer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.Copy(new byte[size], 0, pointer, size);
            var properties = new EventTraceProperties
            {
                Header = new WnodeHeader { BufferSize = (uint)size },
                LoggerNameOffset = (uint)headerSize,
                LogFileNameOffset = (uint)(headerSize + nameBytes)
            };
            Marshal.StructureToPtr(properties, pointer, false);
            var error = ControlTrace(handle, name, pointer, operation);
            return (error, Marshal.PtrToStructure<EventTraceProperties>(pointer));
        }
        finally { Marshal.FreeHGlobal(pointer); }
    }

    private sealed record Receipt(int Pid, long StartedUtcTicks, Guid Id, SessionIdentity Session);
    private sealed record SessionIdentity(ulong Handle, Guid Guid, uint Mode, uint EnableFlags);

    [StructLayout(LayoutKind.Sequential)]
    private struct WnodeHeader
    {
        internal uint BufferSize;
        internal uint ProviderId;
        internal ulong HistoricalContext;
        internal long Timestamp;
        internal Guid Guid;
        internal uint ClientContext;
        internal uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EventTraceProperties
    {
        internal WnodeHeader Header;
        internal uint BufferSize;
        internal uint MinimumBuffers;
        internal uint MaximumBuffers;
        internal uint MaximumFileSize;
        internal uint Mode;
        internal uint FlushTimer;
        internal uint EnableFlags;
        internal int AgeLimit;
        internal uint NumberOfBuffers;
        internal uint FreeBuffers;
        internal uint EventsLost;
        internal uint BuffersWritten;
        internal uint LogBuffersLost;
        internal uint RealTimeBuffersLost;
        internal IntPtr LoggerThreadId;
        internal uint LogFileNameOffset;
        internal uint LoggerNameOffset;
    }

    [DllImport("advapi32.dll", EntryPoint = "ControlTraceW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint ControlTrace(ulong handle, string instanceName, IntPtr properties, uint controlCode);
}

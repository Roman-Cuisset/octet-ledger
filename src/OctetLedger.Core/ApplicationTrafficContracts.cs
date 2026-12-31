namespace OctetLedger.Core;

public enum AppTrafficCapabilityState
{
    Available,
    Unavailable,
    InsufficientPrivileges,
    UnsupportedPlatform,
    RequiresUserConsent
}

public enum AppTrafficScope
{
    Unknown,
    ProcessTcpUdpPayload,
    SocketLevelEstimate,
    InterfaceAttributed,
    ProcessSocketCounters,
    TcpSocketPayloadCounters
}

public enum AppTrafficPrecision
{
    Unavailable,
    Estimated,
    Partial,
    Exact
}

public sealed record AppTrafficAvailability(
    AppTrafficCapabilityState State,
    AppTrafficScope Scope,
    AppTrafficPrecision Precision,
    string? RequiredPrivileges,
    string PlatformMechanism,
    string? Limitations = null)
{
    public bool IsAvailable => State == AppTrafficCapabilityState.Available;
}

public sealed record ProcessIdentity(
    int ProcessId,
    DateTimeOffset? ProcessStartTimeUtc,
    string ProcessName,
    string? ExecutablePath = null,
    bool IsVpnTunnelProcess = false)
{
    /// <summary>Creates a PID-reuse-safe key combining PID and start time when available.</summary>
    public string StableKey => ProcessStartTimeUtc is { } started
        ? $"{ProcessId}:{started.UtcTicks}"
        : $"{ProcessId}:unknown:{ProcessName}";
}

public sealed record AppTrafficMeasurement(
    ProcessIdentity Process,
    DateTimeOffset PeriodStartUtc,
    DateTimeOffset PeriodEndUtc,
    long? BytesReceived,
    long? BytesSent,
    AppTrafficPrecision Precision,
    bool IsEstimated,
    bool IsPartial,
    string? DataQualityNote = null)
{
    public bool IsDataAvailable => Precision != AppTrafficPrecision.Unavailable &&
        BytesReceived is not null && BytesSent is not null;
}

public interface IApplicationTrafficProvider
{
    AppTrafficAvailability GetAvailability();
}

/// <summary>An opt-in source. Cancel the token to stop and drain the source.</summary>
public interface IApplicationTrafficCaptureProvider : IApplicationTrafficProvider
{
    Task CaptureAsync(
        Func<AppTrafficBatch, ValueTask> publish,
        CancellationToken cancellationToken);
}

public static class ApplicationTrafficProviders
{
    public static IApplicationTrafficProvider ForCurrentPlatform()
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(6, 2)) return new WindowsApplicationTrafficProvider();
        if (OperatingSystem.IsLinux() && BitConverter.IsLittleEndian) return new LinuxApplicationTrafficProvider();
        if (OperatingSystem.IsMacOS()) return new MacApplicationTrafficProvider();
        return UnsupportedApplicationTrafficProvider.ForCurrentPlatform();
    }
}

public enum TrafficApplicationKind
{
    Executable,
    ProcessInstance,
    System,
    Unattributed,
    LegacyName
}

public sealed record TrafficApplication(
    string Id,
    string Name,
    TrafficApplicationKind Kind,
    string? ExecutablePath = null);

public sealed record AppTrafficBucket(
    TrafficApplication Application,
    DateTimeOffset HourUtc,
    long BytesReceived,
    long BytesSent);

/// <summary>
/// One publication from a capture. Buckets use UTC hours; coverage describes the
/// publication interval. An empty measured publication differs from a gap.
/// </summary>
public sealed record AppTrafficBatch(
    Guid CaptureId,
    int Sequence,
    DateTimeOffset FromUtc,
    DateTimeOffset ToUtc,
    AppTrafficAvailability Capability,
    IReadOnlyList<AppTrafficBucket> Buckets,
    long? EventsLost = null,
    long OverflowObservations = 0,
    string? Interruption = null,
    bool IsFinal = false);

public sealed class UnsupportedApplicationTrafficProvider : IApplicationTrafficProvider
{
    private readonly AppTrafficAvailability availability;

    public UnsupportedApplicationTrafficProvider(string platformMechanism, string? requiredPrivileges = null, string? limitations = null)
    {
        availability = new AppTrafficAvailability(
            AppTrafficCapabilityState.UnsupportedPlatform,
            AppTrafficScope.Unknown,
            AppTrafficPrecision.Unavailable,
            requiredPrivileges,
            platformMechanism,
            limitations ?? "Per-application traffic attribution is not implemented on this platform in this version.");
    }

    public AppTrafficAvailability GetAvailability() => availability;

    public static IApplicationTrafficProvider ForCurrentPlatform()
    {
        if (OperatingSystem.IsLinux())
        {
            return new UnsupportedApplicationTrafficProvider(
                "linux-ebpf-or-netfilter-pending",
                "CAP_BPF/CAP_NET_ADMIN or root for eBPF/sock_ops attribution",
                "Linux per-application traffic attribution is planned for v0.16.0. Global rtnetlink interface counters remain available without elevated privileges.");
        }

        if (OperatingSystem.IsMacOS())
        {
            return new UnsupportedApplicationTrafficProvider(
                "macos-network-extension-or-nettop-pending",
                "Network Extension entitlement or elevated packet/socket inspection",
                "macOS per-application traffic attribution requires platform entitlements or privileged tooling and is planned for v0.16.0.");
        }

        return new UnsupportedApplicationTrafficProvider(
            "windows-etw-external",
            "Administrator or Performance Log Users group for kernel ETW",
            "Core does not implement Windows per-application ETW collection in this version; use the CLI 'apps' command or the host application's ETW collector.");
    }
}

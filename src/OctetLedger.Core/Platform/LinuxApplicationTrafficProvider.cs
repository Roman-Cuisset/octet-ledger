using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace OctetLedger.Core;

internal sealed class LinuxApplicationTrafficProvider : IApplicationTrafficCaptureProvider
{
    private static readonly AppTrafficAvailability Capability = new(
        AppTrafficCapabilityState.Available, AppTrafficScope.TcpSocketPayloadCounters, AppTrafficPrecision.Partial,
        "Readable /proc/<pid>/fd links for the processes to attribute. No elevated capabilities required for the socket counter dump.",
        "linux-inet-diag",
        "IPv4/IPv6 TCP only in the collector's network namespace. Reports received and acknowledged payload deltas for sockets visible across samples. UDP and short-lived sockets are outside coverage.");

    public AppTrafficAvailability GetAvailability()
    {
        if (!Directory.Exists("/proc/self/fd"))
            return Capability with
            {
                State = AppTrafficCapabilityState.Unavailable,
                Precision = AppTrafficPrecision.Unavailable,
                Limitations = "procfs process file descriptors are unavailable."
            };
        try
        {
            // Query a live TCP socket we own so an idle host does not look like an old kernel.
            using var listener = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork,
                System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
            listener.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
            listener.Listen(1);
            var inode = SocketInode(new FileInfo($"/proc/self/fd/{listener.Handle}").LinkTarget);
            if (inode is not null && LinuxTcpSocketCounters.Read(2, CancellationToken.None).Values.Any(item => item.Inode == inode))
                return Capability;
            return Capability with
            {
                State = AppTrafficCapabilityState.Unavailable,
                Precision = AppTrafficPrecision.Unavailable,
                Limitations = "The kernel did not return TCP_INFO byte counters for a local probe socket."
            };
        }
        catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException or TimeoutException)
        {
            return Capability with
            {
                State = e is UnauthorizedAccessException || e is Win32Exception { NativeErrorCode: 1 or 13 }
                    ? AppTrafficCapabilityState.InsufficientPrivileges : AppTrafficCapabilityState.Unavailable,
                Precision = AppTrafficPrecision.Unavailable,
                Limitations = "TCP counter probe failed: " + e.Message
            };
        }
    }

    public async Task CaptureAsync(Func<AppTrafficBatch, ValueTask> publish, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(publish);
        if (cancellationToken.IsCancellationRequested) return;
        var availability = GetAvailability();
        if (!availability.IsAvailable) throw new InvalidOperationException(availability.Limitations);
        var captureId = Guid.NewGuid();
        var sequence = 0;
        var from = DateTimeOffset.UtcNow;
        Dictionary<ulong, LinuxSocketCounter>? previous = null;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            do
            {
                Dictionary<ulong, LinuxSocketCounter> current;
                try { current = ReadSample(cancellationToken); }
                catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException or TimeoutException)
                {
                    var end = DateTimeOffset.UtcNow;
                    await publish(new AppTrafficBatch(captureId, sequence++, from, end,
                        Capability with { Precision = AppTrafficPrecision.Unavailable }, [], Interruption: e.Message)).ConfigureAwait(false);
                    from = end;
                    previous = null;
                    continue;
                }

                var to = DateTimeOffset.UtcNow;
                if (previous is not null)
                {
                    var capture = new ApplicationTrafficAggregation();
                    RecordDeltas(previous, current, to.AddTicks(-1), capture);
                    var (buckets, overflow) = capture.Drain();
                    await publish(new AppTrafficBatch(captureId, sequence++, from, to, Capability, buckets,
                        OverflowObservations: overflow)).ConfigureAwait(false);
                }
                previous = current;
                from = to;
            } while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }

        await publish(new AppTrafficBatch(captureId, sequence, from, DateTimeOffset.UtcNow,
            Capability with { Precision = AppTrafficPrecision.Unavailable }, [], IsFinal: true)).ConfigureAwait(false);
    }

    internal static void RecordDeltas(Dictionary<ulong, LinuxSocketCounter> previous, Dictionary<ulong, LinuxSocketCounter> current,
        DateTimeOffset timestamp, ApplicationTrafficAggregation capture)
    {
        foreach (var (cookie, now) in current)
        {
            if (!previous.TryGetValue(cookie, out var before) || now.Inode != before.Inode ||
                now.Received < before.Received || now.Acknowledged < before.Acknowledged) continue;
            var application = now.Owner is { } owner && owner == before.Owner
                ? owner.Application
                : TrafficApplicationIdentity.Unattributed;
            capture.Record(timestamp, application, now.Received - before.Received, now.Acknowledged - before.Acknowledged);
        }
    }

    private static Dictionary<ulong, LinuxSocketCounter> ReadSample(CancellationToken cancellationToken)
    {
        var counters = LinuxTcpSocketCounters.Read(2, cancellationToken);
        foreach (var item in LinuxTcpSocketCounters.Read(10, cancellationToken))
            counters.TryAdd(item.Key, item.Value);
        var needed = counters.Values.Select(item => item.Inode).ToHashSet();
        var owners = ReadOwners(needed, cancellationToken);
        foreach (var cookie in counters.Keys)
        {
            var counter = counters[cookie];
            if (owners.TryGetValue(counter.Inode, out var owner)) counters[cookie] = counter with { Owner = owner };
        }
        return counters;
    }

    private static Dictionary<uint, LinuxSocketOwner?> ReadOwners(HashSet<uint> needed, CancellationToken cancellationToken)
    {
        var owners = new Dictionary<uint, LinuxSocketOwner?>();
        if (needed.Count == 0) return owners;
        var descriptors = 0;
        var processes = 0;
        var elapsed = Stopwatch.StartNew();
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!int.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out var pid)) continue;
            if (++processes > 32_768 || elapsed.Elapsed > TimeSpan.FromSeconds(2)) return [];
            try
            {
                var before = TrafficApplicationIdentity.ReadProcess(pid);
                if (before?.ProcessStartTimeUtc is null) continue;
                var matching = new HashSet<uint>();
                foreach (var descriptor in Directory.EnumerateFileSystemEntries(Path.Combine(directory, "fd")))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (++descriptors > 262_144 || elapsed.Elapsed > TimeSpan.FromSeconds(2)) return [];
                    if (SocketInode(new FileInfo(descriptor).LinkTarget) is { } inode && needed.Contains(inode))
                        matching.Add(inode);
                }
                if (matching.Count == 0 || TrafficApplicationIdentity.ReadProcess(pid) != before) continue;
                var owner = new LinuxSocketOwner(before.StableKey, TrafficApplicationIdentity.Resolve("linux", before));
                foreach (var inode in matching)
                {
                    if (!owners.TryAdd(inode, owner) && owners[inode] != owner) owners[inode] = null;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // /proc links can disappear or be inaccessible. Such ownership is not inferred from the socket UID.
            }
        }
        return owners;
    }

    private static uint? SocketInode(string? link) =>
        link is not null && link.StartsWith("socket:[", StringComparison.Ordinal) && link.EndsWith(']') &&
        uint.TryParse(link.AsSpan(8, link.Length - 9), NumberStyles.None, CultureInfo.InvariantCulture, out var inode)
            ? inode : null;
}

internal sealed record LinuxSocketOwner(string ProcessInstance, TrafficApplication Application);
internal readonly record struct LinuxSocketCounter(uint Inode, long Received, long Acknowledged, LinuxSocketOwner? Owner = null);

internal static class LinuxTcpSocketCounters
{
    private const int Netlink = 16;
    private const int SocketDiag = 4;
    private const int HeaderSize = 16;
    private const int InetDiagSize = 72;
    private const int TcpInfoRequiredSize = 136;
    private const ushort DiagByFamily = 20;
    private const int MaximumSockets = 65_536;

    internal static Dictionary<ulong, LinuxSocketCounter> Read(byte family, CancellationToken cancellationToken)
    {
        var fd = socket(Netlink, 2 | 0x80000, SocketDiag); // SOCK_DGRAM | SOCK_CLOEXEC
        if (fd < 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
        try
        {
            var kernel = new byte[12]; // sockaddr_nl, pid 0 addresses the kernel
            BinaryPrimitives.WriteUInt16LittleEndian(kernel, Netlink);
            var request = new byte[HeaderSize + 56]; // inet_diag_req_v2
            BinaryPrimitives.WriteUInt32LittleEndian(request, (uint)request.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(4), DiagByFamily);
            BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(6), 0x301); // NLM_F_REQUEST | NLM_F_DUMP
            BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(8), 1);
            request[16] = family;
            request[17] = 6; // IPPROTO_TCP
            request[18] = 2; // 1 << (INET_DIAG_INFO - 1)
            BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(20), uint.MaxValue);
            if (sendto(fd, request, (nuint)request.Length, 0, kernel, (uint)kernel.Length) != request.Length)
                throw new Win32Exception(Marshal.GetLastPInvokeError());

            var rows = new Dictionary<ulong, LinuxSocketCounter>();
            var buffer = new byte[65_536];
            var sender = new byte[12];
            var deadline = Stopwatch.StartNew();
            var descriptor = new PollDescriptor { Fd = fd, Events = 1 };
            while (deadline.Elapsed < TimeSpan.FromSeconds(2))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var ready = poll(ref descriptor, 1, 100);
                if (ready < 0)
                {
                    var errno = Marshal.GetLastPInvokeError();
                    if (errno == 4) continue; // EINTR
                    throw new Win32Exception(errno);
                }
                if (ready == 0) continue;
                var senderLength = (uint)sender.Length;
                var length = recvfrom(fd, buffer, (nuint)buffer.Length, 0x20, sender, ref senderLength);
                if (length < 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
                if (senderLength != sender.Length || BinaryPrimitives.ReadUInt16LittleEndian(sender) != Netlink ||
                    BinaryPrimitives.ReadUInt32LittleEndian(sender.AsSpan(4)) != 0)
                    throw new IOException("TCP socket counter reply did not come from the kernel.");
                if (length == 0 || length > buffer.Length) throw new IOException("Incomplete TCP socket counter datagram.");
                if (Parse(buffer.AsSpan(0, (int)length), rows)) return rows;
            }
            throw new TimeoutException("TCP socket counter dump timed out.");
        }
        finally { _ = close(fd); }
    }

    internal static bool Parse(ReadOnlySpan<byte> data, Dictionary<ulong, LinuxSocketCounter> rows)
    {
        while (data.Length >= HeaderSize)
        {
            var size = BinaryPrimitives.ReadUInt32LittleEndian(data);
            if (size < HeaderSize || size > data.Length) throw new IOException("Invalid TCP socket counter message length.");
            var flags = BinaryPrimitives.ReadUInt16LittleEndian(data[6..]);
            if ((flags & 0x10) != 0) throw new IOException("The kernel interrupted the TCP socket counter dump.");
            if (BinaryPrimitives.ReadUInt32LittleEndian(data[8..]) != 1) throw new IOException("Unexpected TCP socket counter sequence.");
            var payload = data.Slice(HeaderSize, (int)size - HeaderSize);
            switch (BinaryPrimitives.ReadUInt16LittleEndian(data[4..]))
            {
                case 2: // NLMSG_ERROR
                case 3: // NLMSG_DONE
                    if (payload.Length >= 4 && BinaryPrimitives.ReadInt32LittleEndian(payload) is var error && error != 0)
                        throw new Win32Exception(-error);
                    return true;
                case DiagByFamily:
                    Add(payload, rows);
                    break;
                default:
                    throw new IOException("Unexpected TCP socket counter message.");
            }
            var aligned = ((int)size + 3) & ~3;
            if (aligned > data.Length) throw new IOException("Invalid TCP socket counter alignment.");
            data = data[aligned..];
        }
        if (!data.IsEmpty) throw new IOException("Truncated TCP socket counter header.");
        return false;
    }

    private static void Add(ReadOnlySpan<byte> payload, Dictionary<ulong, LinuxSocketCounter> rows)
    {
        if (payload.Length < InetDiagSize) throw new IOException("Truncated inet_diag message.");
        var cookie = BinaryPrimitives.ReadUInt64LittleEndian(payload[44..]);
        var inode = BinaryPrimitives.ReadUInt32LittleEndian(payload[68..]);
        if (inode == 0 || cookie == ulong.MaxValue) return;
        var attributes = payload[InetDiagSize..];
        while (attributes.Length >= 4)
        {
            var length = BinaryPrimitives.ReadUInt16LittleEndian(attributes);
            if (length < 4 || length > attributes.Length) throw new IOException("Invalid TCP socket counter attribute length.");
            if (BinaryPrimitives.ReadUInt16LittleEndian(attributes[2..]) == 2 && length >= TcpInfoRequiredSize + 4)
            {
                var info = attributes.Slice(4, length - 4);
                var tx = BinaryPrimitives.ReadUInt64LittleEndian(info[120..]); // tcpi_bytes_acked
                var rx = BinaryPrimitives.ReadUInt64LittleEndian(info[128..]); // tcpi_bytes_received
                if (rows.Count >= MaximumSockets) throw new IOException("The TCP socket counter dump exceeded its collection bound.");
                if (rx <= long.MaxValue && tx <= long.MaxValue) rows.TryAdd(cookie, new(inode, (long)rx, (long)tx));
                return;
            }
            var aligned = (length + 3) & ~3;
            if (aligned > attributes.Length) throw new IOException("Invalid TCP socket counter attribute alignment.");
            attributes = attributes[aligned..];
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollDescriptor
    {
        internal int Fd;
        internal short Events;
        internal short ReturnedEvents;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int socket(int domain, int type, int protocol);

    [DllImport("libc", SetLastError = true)]
    private static extern nint sendto(int fd, byte[] buffer, nuint length, int flags, byte[] address, uint addressLength);

    [DllImport("libc", SetLastError = true)]
    private static extern nint recvfrom(int fd, byte[] buffer, nuint length, int flags, byte[] address, ref uint addressLength);

    [DllImport("libc", SetLastError = true)]
    private static extern int poll(ref PollDescriptor descriptor, nuint count, int timeout);

    [DllImport("libc")]
    private static extern int close(int fd);
}

namespace OctetLedger.Core;

public enum CounterDeltaOutcome
{
    Measured,
    Zero,
    BaselineCreated,
    CounterReset,
    CounterWrapped32Bit,
    CounterUnavailable,
    ClockNotAdvanced,
    InterfaceChanged,
    InterfaceIdReused,
    LongIntervalGap
}

public sealed record CounterDeltaResult(
    CounterDeltaOutcome Outcome,
    long BytesReceivedDelta,
    long BytesSentDelta,
    double DurationSeconds,
    bool IsEstimated,
    bool IsGap,
    string? Reason = null);

public static class CounterDeltaCalculator
{
    public const ulong Counter32Modulus = 1UL << 32; // 4 GiB

    public static CounterDeltaResult Calculate(
        NetworkInterfaceSample? previous,
        NetworkInterfaceSample current,
        double longIntervalThresholdSeconds = OctetLedgerDefaults.LongObservationWarningSeconds,
        bool allow32BitWraparound = false,
        double maxPlausibleBytesPerSecond = 12_500_000_000d) // 100 Gbps ceiling for wraparound sanity
    {
        ArgumentNullException.ThrowIfNull(current);

        if (!current.CountersAvailable || current.Reliability == NetworkCounterReliability.Unavailable)
        {
            return new(CounterDeltaOutcome.CounterUnavailable, 0, 0, 0, false, true, "counters_unavailable");
        }

        if (previous is null)
        {
            return new(CounterDeltaOutcome.BaselineCreated, 0, 0, 0, false, false, "initial_baseline");
        }

        if (!previous.CountersAvailable || previous.Reliability == NetworkCounterReliability.Unavailable)
        {
            return new(CounterDeltaOutcome.BaselineCreated, 0, 0, 0, false, true, "recovered_from_unavailable");
        }

        if (!string.Equals(previous.Snapshot.Id, current.Snapshot.Id, StringComparison.OrdinalIgnoreCase))
        {
            return new(CounterDeltaOutcome.InterfaceChanged, 0, 0, 0, false, true, "interface_id_mismatch");
        }

        // Detect OS interface index reuse when both samples expose a system index and names diverge unexpectedly
        // or the link kind changed (e.g. tunnel deleted and recreated under same name/index).
        if (HasIdentityChanged(previous, current))
        {
            return new(CounterDeltaOutcome.InterfaceIdReused, 0, 0, 0, false, true, "interface_identity_changed");
        }

        var duration = (current.Snapshot.CapturedAt - previous.Snapshot.CapturedAt).TotalSeconds;
        if (duration <= 0)
        {
            return new(CounterDeltaOutcome.ClockNotAdvanced, 0, 0, 0, false, true, "clock_not_advanced");
        }

        var rxPrev = previous.Snapshot.BytesReceived;
        var rxCurr = current.Snapshot.BytesReceived;
        var txPrev = previous.Snapshot.BytesSent;
        var txCurr = current.Snapshot.BytesSent;

        if (rxPrev < 0 || rxCurr < 0 || txPrev < 0 || txCurr < 0)
        {
            return new(CounterDeltaOutcome.CounterReset, 0, 0, duration, false, true, "negative_counter_reading");
        }

        var decreased = rxCurr < rxPrev || txCurr < txPrev;
        var wrapped = false;
        long rxDelta;
        long txDelta;

        if (decreased)
        {
            var canWrap = allow32BitWraparound &&
                previous.CounterWidth == NetworkCounterWidth.Bits32 &&
                current.CounterWidth == NetworkCounterWidth.Bits32 &&
                (ulong)rxPrev <= uint.MaxValue && (ulong)rxCurr <= uint.MaxValue &&
                (ulong)txPrev <= uint.MaxValue && (ulong)txCurr <= uint.MaxValue;

            if (!canWrap)
            {
                return new(CounterDeltaOutcome.CounterReset, 0, 0, duration, false, true, "counter_reset");
            }

            var rxWrapped = ComputeDeltaWith32BitWrap((ulong)rxPrev, (ulong)rxCurr);
            var txWrapped = ComputeDeltaWith32BitWrap((ulong)txPrev, (ulong)txCurr);
            var rxRate = rxWrapped / duration;
            var txRate = txWrapped / duration;
            if (rxRate > maxPlausibleBytesPerSecond || txRate > maxPlausibleBytesPerSecond)
            {
                return new(CounterDeltaOutcome.CounterReset, 0, 0, duration, false, true, "counter_reset_exceeds_rate_bound");
            }

            rxDelta = (long)rxWrapped;
            txDelta = (long)txWrapped;
            wrapped = true;
        }
        else
        {
            rxDelta = rxCurr - rxPrev;
            txDelta = txCurr - txPrev;
        }

        var isEstimated = wrapped ||
            previous.Reliability == NetworkCounterReliability.Estimated ||
            current.Reliability == NetworkCounterReliability.Estimated;

        if (duration > longIntervalThresholdSeconds)
        {
            // Never split or fabricate historical distribution across the missed interval.
            return new(
                wrapped ? CounterDeltaOutcome.CounterWrapped32Bit : CounterDeltaOutcome.LongIntervalGap,
                rxDelta,
                txDelta,
                duration,
                isEstimated,
                IsGap: true,
                wrapped ? "wrapped_32bit_after_gap" : "long_interval_observed");
        }

        if (wrapped)
        {
            return new(CounterDeltaOutcome.CounterWrapped32Bit, rxDelta, txDelta, duration, true, false, "wrapped_32bit");
        }

        if (rxDelta == 0 && txDelta == 0)
        {
            return new(CounterDeltaOutcome.Zero, 0, 0, duration, isEstimated, false, "no_traffic");
        }

        return new(CounterDeltaOutcome.Measured, rxDelta, txDelta, duration, isEstimated, false);
    }

    public static TrafficRate CalculateMonotonicRate(
        long previousBytesReceived,
        long previousBytesSent,
        long currentBytesReceived,
        long currentBytesSent,
        TimeSpan elapsed)
    {
        if (elapsed <= TimeSpan.Zero ||
            previousBytesReceived < 0 || previousBytesSent < 0 ||
            currentBytesReceived < previousBytesReceived ||
            currentBytesSent < previousBytesSent)
        {
            return new TrafficRate(0, 0);
        }

        var seconds = elapsed.TotalSeconds;
        return new TrafficRate(
            (currentBytesReceived - previousBytesReceived) / seconds,
            (currentBytesSent - previousBytesSent) / seconds);
    }

    public static long ClampToInt64(ulong value) => value > long.MaxValue ? long.MaxValue : (long)value;

    private static ulong ComputeDeltaWith32BitWrap(ulong previous, ulong current) =>
        current >= previous ? current - previous : Counter32Modulus - previous + current;

    private static bool HasIdentityChanged(NetworkInterfaceSample previous, NetworkInterfaceSample current)
    {
        if (previous.SystemIndex is int prevIdx && current.SystemIndex is int currIdx && prevIdx != currIdx)
            return true;

        if (!string.IsNullOrWhiteSpace(previous.LinkKind) && !string.IsNullOrWhiteSpace(current.LinkKind) &&
            !string.Equals(previous.LinkKind, current.LinkKind, StringComparison.OrdinalIgnoreCase))
            return true;

        if (!string.IsNullOrWhiteSpace(previous.Snapshot.Type) && !string.IsNullOrWhiteSpace(current.Snapshot.Type) &&
            !string.Equals(previous.Snapshot.Type, current.Snapshot.Type, StringComparison.OrdinalIgnoreCase) &&
            (previous.Snapshot.Type == "Loopback" || current.Snapshot.Type == "Loopback" ||
             previous.Snapshot.Type == "Tunnel" || current.Snapshot.Type == "Tunnel"))
            return true;

        return false;
    }
}

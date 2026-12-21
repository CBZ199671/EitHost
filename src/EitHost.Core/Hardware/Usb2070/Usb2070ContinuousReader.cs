using System.Diagnostics;

namespace EitHost.Core.Hardware.Usb2070;

/// <summary>Checks that a successful continuous ReadAD actually delivered new samples.</summary>
public sealed class Usb2070ContinuousReader(Usb2070Session session, Usb2070AcquisitionSettings settings)
{
    // ReadAD returns BOOL, not a byte count. A stale successful return can leave
    // the entire caller-owned buffer untouched when a second board stops.
    private static ReadOnlySpan<ushort> Marker => [0x71BC, 0x0295, 0xFC45, 0x896A, 0xB60B, 0x4987, 0x03C6, 0xD712];
    private ushort[]? previous;
    private long? restartedAt;
    private long freshRows;

    public int Read(ushort[] buffer, CancellationToken token, out bool restarted)
    {
        restarted = false;
        token.ThrowIfCancellationRequested();
        if (settings.TriggerMode != Usb2070TriggerMode.Continue || buffer.Length < 2 * Marker.Length)
            return session.Read(buffer, checked((uint)buffer.Length));

        if (!ReadFresh(buffer))
        {
            token.ThrowIfCancellationRequested();
            // Retry only the receive side of this continuous session. Never
            // retrigger the DDS, rebind a board, or loop on a stalled driver.
            if (restartedAt.HasValue) throw StaleRead();
            session.StopAcquisition();
            token.ThrowIfCancellationRequested();
            session.StartAcquisition(settings);
            restarted = true;
            restartedAt = Stopwatch.GetTimestamp();
            freshRows = 0;
            token.ThrowIfCancellationRequested();
            if (!ReadFresh(buffer)) throw StaleRead();
        }

        if (previous?.Length != buffer.Length) previous = new ushort[buffer.Length];
        buffer.CopyTo(previous, 0);
        freshRows += buffer.Length / Usb2070Constants.RequiredMeasurementChannelCount;
        if (restartedAt is long start && freshRows >= settings.SampleRateHz &&
            Stopwatch.GetElapsedTime(start) >= TimeSpan.FromSeconds(1))
            restartedAt = null;
        return buffer.Length;
    }

    private bool ReadFresh(ushort[] buffer)
    {
        var head = buffer.AsSpan(0, Marker.Length);
        var tail = buffer.AsSpan(buffer.Length - Marker.Length);
        Marker.CopyTo(head);
        Marker.CopyTo(tail);
        var started = Stopwatch.GetTimestamp();
        var count = session.Read(buffer, checked((uint)buffer.Length));
        var readTime = Stopwatch.GetElapsedTime(started);
        if (count != buffer.Length || head.SequenceEqual(Marker) || tail.SequenceEqual(Marker))
            return false;

        // A driver can also copy the last transfer back. Require both bit-for-bit
        // identity and an implausibly short read, not just a quiet or repeating signal.
        var nominalSeconds = (double)count / Usb2070Constants.RequiredMeasurementChannelCount / settings.SampleRateHz;
        return previous is null || readTime.TotalSeconds >= nominalSeconds / 4 ||
            !buffer.AsSpan().SequenceEqual(previous) || !buffer.AsSpan().ContainsAnyExcept(buffer[0]);
    }

    private Usb2070NativeException StaleRead() => new(new Usb2070OperationError("ReadAD",
        $"读取 USB2070 #{session.Device.DeviceNumber} 数据失败：驱动未返回新样本，重新初始化采集后仍异常，已拒绝重复数据。",
        session.Device.DeviceNumber));
}

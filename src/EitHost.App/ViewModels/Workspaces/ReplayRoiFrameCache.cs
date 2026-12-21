using System.IO;
using System.Runtime.InteropServices;

namespace EitHost.App.ViewModels.Workspaces;

internal readonly record struct ReplayRoiFrameValues(
    double[] Conductivity, int? ReferenceEpoch, string? MeasurementFlag, DateTimeOffset CapturedAt, double QualityWeight);

/// <summary>
/// Owned by a single replay selection. Never holds an HDF5 handle or writes into the experiment.
/// The caller consumes each vector immediately. Disk-backed reads reuse a single scratch buffer.
/// </summary>
internal sealed class ReplayRoiFrameCache(Action<string> diagnostic, long memoryLimit = 16L << 20,
    long diskLimit = 4L << 30) : IDisposable
{
    private readonly record struct Entry(ReplayRoiFrameValues Frame, long Offset, int Length);
    private readonly Dictionary<int, Entry> entries = [];
    private long memoryBytes;
    private long diskBytes;
    private long nextSpaceCheck;
    private FileStream? spill;
    private double[]? scratch;
    private bool stopWriting;
    private bool disposed;

    internal bool TryRead(int block, out ReplayRoiFrameValues frame)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        frame = default;
        if (!entries.TryGetValue(block, out var entry)) return false;
        if (entry.Offset < 0)
        {
            frame = entry.Frame;
            return true;
        }
        if (spill is null) return false;
        try
        {
            if (scratch?.Length != entry.Length) scratch = new double[entry.Length];
            if (spill.Position != entry.Offset) spill.Position = entry.Offset;
            spill.ReadExactly(MemoryMarshal.AsBytes(scratch.AsSpan()));
            frame = entry.Frame with { Conductivity = scratch };
            return true;
        }
        catch (Exception ex) when (IsTemporaryFileError(ex))
        {
            DisableSpill(ex);
            return false;
        }
    }

    internal void Remember(int block, ReplayRoiFrameValues frame)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (stopWriting || entries.ContainsKey(block)) return;
        var vector = frame.Conductivity;
        var size = (long)vector.Length * sizeof(double);
        if (memoryBytes + size + 128 <= memoryLimit)
        {
            // The source has transferred ownership of this immutable vector to the replay.
            entries.Add(block, new(frame, -1, vector.Length));
            memoryBytes += size + 128;
            return;
        }

        if (diskBytes + size > diskLimit)
        {
            stopWriting = true;
            return;
        }
        try
        {
            if (diskBytes + size > nextSpaceCheck)
            {
                // Leave headroom for the OS and any concurrent acquisition.
                var directory = Path.GetTempPath();
                var free = new DriveInfo(Path.GetPathRoot(directory)!).AvailableFreeSpace;
                if (free < (2L << 30) + size + (64L << 20))
                {
                    stopWriting = true;
                    return;
                }
                nextSpaceCheck = diskBytes + size + (64L << 20);
                spill ??= new FileStream(Path.Combine(directory, $"EitHost-ROI-{Guid.NewGuid():N}.tmp"),
                    FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 128 * 1024,
                    FileOptions.DeleteOnClose | FileOptions.SequentialScan);
            }
            if (spill!.Position != diskBytes) spill.Position = diskBytes;
            spill.Write(MemoryMarshal.AsBytes(vector.AsSpan()));
            entries.Add(block, new(frame with { Conductivity = [] }, diskBytes, vector.Length));
            diskBytes += size;
        }
        catch (Exception ex) when (IsTemporaryFileError(ex))
        {
            DisableSpill(ex);
        }
    }

    private static bool IsTemporaryFileError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException
            or System.Security.SecurityException;

    private void DisableSpill(Exception ex)
    {
        stopWriting = true;
        CloseSpill();
        diagnostic($"Replay ROI temporary cache unavailable, using source frames: {ex.Message}");
    }

    private void CloseSpill()
    {
        var file = spill;
        spill = null;
        scratch = null;
        try { file?.Dispose(); }
        catch (Exception ex) when (IsTemporaryFileError(ex))
        {
            diagnostic($"Replay ROI cache cleanup: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        CloseSpill();
        entries.Clear();
    }
}

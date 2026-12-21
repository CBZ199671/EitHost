using System.Runtime.InteropServices;
using System.Text;
using HDF.PInvoke;

namespace EitHost.Core.Storage.Hdf5;

internal sealed record Hdf5BlockStageState(
    string BlockRoot, bool HasCommittedStage, bool RequiresLegacyMigration, bool[] StagesCommitted);

/// <summary>Reads only the identity and commit markers needed before a stage append.</summary>
internal static class Hdf5BlockStageInspector
{
    internal static Hdf5BlockStageState Inspect(
        string path, string blockRoot, Guid runId, int blockNumber, long start, long end,
        IReadOnlyList<string> stages)
    {
        var file = Hdf5IncrementalStageAppender.OpenFileWithStrongClose(
            access => Hdf5NativeFile.Open(path, H5F.ACC_RDONLY, access), $"inspect derived artifact '{path}'",
            leaseProbePath: path, leaseProbeAccess: FileAccess.Read);
        using var nativeCall = Hdf5NativeCallGate.Enter();
        Exception? primaryException = null;
        try
        {
            bool Exists(string relativePath) => H5L.exists(file, relativePath, H5P.DEFAULT) > 0;
            if (blockRoot.Length > 0 && Exists("/metadata/run/block_number")) blockRoot = string.Empty;
            if (blockRoot.Length > 0 && !Exists(blockRoot))
                return new(blockRoot, false, false, new bool[stages.Count]);

            var runRoot = blockRoot + "/metadata/run";
            if (!Guid.TryParse(ReadString(file, runRoot + "/experiment_run_id"), out var storedRun) ||
                storedRun != runId ||
                ReadScalar<int>(file, runRoot + "/block_number", H5T.NATIVE_INT32) != blockNumber ||
                ReadScalar<long>(file, runRoot + "/source_start_sample_index", H5T.NATIVE_INT64) != start ||
                ReadScalar<long>(file, runRoot + "/source_end_sample_index", H5T.NATIVE_INT64) != end)
                throw new InvalidDataException("Derived block HDF5 identity does not match the stage being merged.");

            var formatPath = runRoot + "/artifact_format";
            var currentFormat = Exists(formatPath) && ReadString(file, formatPath) == "derived_block_v2";
            bool IsCommitted(string stage)
            {
                var marker = blockRoot + $"/metadata/stages/{stage}/complete";
                if (Exists(marker)) return ReadScalar<int>(file, marker, H5T.NATIVE_INT32) == 1;
                var payload = stage switch
                {
                    "demod" => "/demod", "diagnostics" => "/diagnostics",
                    "reconstruction" => "/reconstruction", "reference_candidates" => "/candidates",
                    _ => null
                };
                return !currentFormat && payload is not null && Exists(blockRoot + payload);
            }

            var committed = stages.Select(IsCommitted).ToArray();
            var hasCommitted = committed.Any(value => value) ||
                new[] { "demod", "diagnostics", "reconstruction", "reference_candidates" }.Any(IsCommitted);
            return new(blockRoot, hasCommitted, blockRoot.Length == 0 && !currentFormat, committed);
        }
        catch (Exception ex)
        {
            primaryException = ex;
            throw;
        }
        finally
        {
            Hdf5IncrementalStageAppender.CloseFileChecked(file, $"close inspected artifact '{path}'", primaryException);
        }
    }

    private static long OpenScalar(long file, string path)
    {
        var dataset = H5D.open(file, path);
        EnsureValid(dataset, $"open '{path}'");
        var space = -1L;
        try
        {
            space = H5D.get_space(dataset);
            EnsureValid(space, $"inspect shape '{path}'");
            if (H5S.get_simple_extent_npoints(space) != 1)
                throw new InvalidDataException($"Derived block metadata must contain one value: {path}.");
            return dataset;
        }
        catch
        {
            H5D.close(dataset);
            throw;
        }
        finally
        {
            if (space >= 0) H5S.close(space);
        }
    }

    private static T ReadScalar<T>(long file, string path, long type) where T : unmanaged
    {
        var dataset = OpenScalar(file, path);
        var value = new T[1];
        var pin = GCHandle.Alloc(value, GCHandleType.Pinned);
        try
        {
            EnsureValid(H5D.read(dataset, type, H5S.ALL, H5S.ALL, H5P.DEFAULT, pin.AddrOfPinnedObject()), $"read '{path}'");
            return value[0];
        }
        finally
        {
            pin.Free();
            H5D.close(dataset);
        }
    }

    private static string ReadString(long file, string path)
    {
        var dataset = OpenScalar(file, path);
        var type = -1L;
        try
        {
            type = H5D.get_type(dataset);
            EnsureValid(type, $"inspect type '{path}'");
            if (H5T.get_class(type) != H5T.class_t.STRING)
                throw new InvalidDataException($"Derived block metadata must be a string: {path}.");
            var variable = H5T.is_variable_str(type);
            EnsureValid(variable, $"inspect string '{path}'");
            if (variable > 0)
            {
                var pointers = new IntPtr[1];
                var pin = GCHandle.Alloc(pointers, GCHandleType.Pinned);
                try
                {
                    EnsureValid(H5D.read(dataset, type, H5S.ALL, H5S.ALL, H5P.DEFAULT, pin.AddrOfPinnedObject()), $"read '{path}'");
                    return Marshal.PtrToStringUTF8(pointers[0]) ?? string.Empty;
                }
                finally
                {
                    pin.Free();
                    if (pointers[0] != IntPtr.Zero) H5.free_memory(pointers[0]);
                }
            }

            var length = checked((int)H5T.get_size(type).ToInt64());
            if (length < 1 || length > 1024 * 1024)
                throw new InvalidDataException($"Invalid derived metadata string length: {path}.");
            var bytes = new byte[length];
            var fixedPin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try
            {
                EnsureValid(H5D.read(dataset, type, H5S.ALL, H5S.ALL, H5P.DEFAULT, fixedPin.AddrOfPinnedObject()), $"read '{path}'");
                return Encoding.UTF8.GetString(bytes).TrimEnd('\0');
            }
            finally { fixedPin.Free(); }
        }
        finally
        {
            if (type >= 0) H5T.close(type);
            H5D.close(dataset);
        }
    }

    private static void EnsureValid(long result, string operation)
    {
        if (result < 0) throw new IOException($"Native HDF5 failed to {operation}.");
    }
}

using System.Runtime.InteropServices;
using System.Text;
using EitHost.Core.Demodulation;
using EitHost.Core.Storage.Catalog;
using HDF.PInvoke;

namespace EitHost.Core.Storage.Hdf5;

internal sealed record OfflineDemodBlockData(
    double[]? Target,
    bool? HighQuality,
    double[]? FullAmplitude256,
    double[]? FullReal256,
    double[]? FullImaginary256,
    string? TimeDivisionJson,
    string? MeasurementFlag = null,
    TrustedPartialMeasurements? TrustedPartial = null);

internal sealed record OfflineReconstructionBlockData(
    double[]? Conductivity,
    string? MetadataJson);

/// <summary>Reads offline input and output blocks through one native HDF5 file lease.</summary>
internal sealed class Hdf5OfflineShardReader : IDisposable
{
    private readonly string path;
    private readonly long file;
    private bool disposed;

    internal Hdf5OfflineShardReader(string path)
    {
        this.path = Path.GetFullPath(path);
        file = Hdf5IncrementalStageAppender.OpenFileWithStrongClose(
            access => Hdf5NativeFile.Open(this.path, H5F.ACC_RDONLY, access),
            $"open offline demod shard '{this.path}'",
            leaseProbePath: this.path,
            leaseProbeAccess: FileAccess.Read);
    }

    internal OfflineDemodBlockData ReadBlock(Guid runId, int blockNumber)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        using var nativeCall = Hdf5NativeCallGate.Enter();
        var root = ValidatedBlockRoot(runId, blockNumber);

        bool? highQuality = Exists(root + "/quality/is_high_quality") ? ReadBoolean(root + "/quality/is_high_quality") : null;
        return new OfflineDemodBlockData(
            ReadOptionalDoubles(root + "/demod/mean_amplitude_208"),
            highQuality,
            ReadOptionalDoubles(root + "/demod/mean_full_amplitude_256"),
            ReadOptionalDoubles(root + "/demod/mean_full_real_256"),
            ReadOptionalDoubles(root + "/demod/mean_full_imaginary_256"),
            Exists(root + "/demod/time_division_json")
                ? ReadString(root + "/demod/time_division_json") : null,
            Exists(root + "/demod/measurement_flag") ? ReadString(root + "/demod/measurement_flag") : null,
            highQuality == false ? ReadTrustedPartial(root + "/demod/") : null);
    }

    private TrustedPartialMeasurements? ReadTrustedPartial(string path)
    {
        // HDF5 converts the stored integer sample counts to doubles. Validate
        // the range and integrality before recovering the typed counts.
        if (ReadOptionalDoubles(path + "trusted_count_208") is not { Length: 208 } counts ||
            counts.Any(v => !double.IsFinite(v) || v < 0 || v > int.MaxValue || v != Math.Truncate(v)) ||
            ReadOptionalDoubles(path + "trusted_amplitude_208") is not { Length: 208 } amplitude ||
            ReadOptionalDoubles(path + "trusted_real_208") is not { Length: 208 } real ||
            ReadOptionalDoubles(path + "trusted_imaginary_208") is not { Length: 208 } imaginary)
            return null;
        return new(amplitude, real, imaginary, Array.ConvertAll(counts, v => (int)v));
    }

    internal string ReadReferenceCandidateMetadata(Guid runId, int blockNumber)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        using var nativeCall = Hdf5NativeCallGate.Enter();
        var root = ValidatedBlockRoot(runId, blockNumber);
        return ReadString(root + "/candidates/metadata_json");
    }

    internal (double[,] Voltage, double[,] Real, double[,] Imaginary) ReadReferenceCandidateVectors(
        int blockNumber)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        using var nativeCall = Hdf5NativeCallGate.Enter();
        var root = Exists(DataRootLayout.GetDerivedBlockRoot(blockNumber))
            ? DataRootLayout.GetDerivedBlockRoot(blockNumber) : string.Empty;
        return (
            ReadDoubleMatrix(root + "/candidates/voltage_208"),
            ReadDoubleMatrix(root + "/candidates/full_real_256"),
            ReadDoubleMatrix(root + "/candidates/full_imaginary_256"));
    }

    internal OfflineReconstructionBlockData ReadReconstruction(int blockNumber, string datasetPath)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        using var nativeCall = Hdf5NativeCallGate.Enter();
        var root = DataRootLayout.GetDerivedBlockRoot(blockNumber);
        return new OfflineReconstructionBlockData(
            ReadOptionalDoubles(datasetPath),
            Exists(root + "/metadata/reconstruction_json")
                ? ReadString(root + "/metadata/reconstruction_json") : null);
    }

    internal double[] ReadVector(string datasetPath)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        using var nativeCall = Hdf5NativeCallGate.Enter();
        return ReadDoubles(datasetPath);
    }

    private bool Exists(string datasetPath) => H5L.exists(file, datasetPath, H5P.DEFAULT) > 0;

    private string ValidatedBlockRoot(Guid runId, int blockNumber)
    {
        var candidateRoot = DataRootLayout.GetDerivedBlockRoot(blockNumber);
        var root = Exists(candidateRoot) ? candidateRoot : string.Empty;
        if (!Guid.TryParse(ReadString(root + "/metadata/run/experiment_run_id"), out var storedRunId) ||
            storedRunId != runId ||
            ReadInt32(root + "/metadata/run/block_number") != blockNumber)
        {
            throw new InvalidDataException($"block {blockNumber} 的 HDF5 身份与 catalog 不一致。");
        }

        return root;
    }

    private double[]? ReadOptionalDoubles(string datasetPath) =>
        Exists(datasetPath) ? ReadDoubles(datasetPath) : null;

    private double[] ReadDoubles(string datasetPath)
    {
        var dataset = OpenDataset(datasetPath);
        var space = -1L;
        try
        {
            space = H5D.get_space(dataset);
            EnsureValid(space, $"read dataspace '{datasetPath}'");
            var rank = H5S.get_simple_extent_ndims(space);
            if (rank != 1)
            {
                throw new InvalidDataException($"Offline demod vector has an invalid shape: {datasetPath}.");
            }

            var dimensions = new ulong[1];
            EnsureSuccess(H5S.get_simple_extent_dims(space, dimensions, null),
                $"read dimensions '{datasetPath}'");
            if (dimensions[0] > int.MaxValue)
            {
                throw new InvalidDataException($"Offline vector is too long: {datasetPath}.");
            }

            var values = new double[checked((int)dimensions[0])];
            if (values.Length == 0) return values;
            var pin = GCHandle.Alloc(values, GCHandleType.Pinned);
            try
            {
                EnsureSuccess(H5D.read(dataset, H5T.NATIVE_DOUBLE, H5S.ALL, H5S.ALL,
                    H5P.DEFAULT, pin.AddrOfPinnedObject()), $"read '{datasetPath}'");
            }
            finally
            {
                pin.Free();
            }

            return values;
        }
        finally
        {
            if (space >= 0) H5S.close(space);
            H5D.close(dataset);
        }
    }

    private double[,] ReadDoubleMatrix(string datasetPath)
    {
        var dataset = OpenDataset(datasetPath);
        var space = -1L;
        try
        {
            space = H5D.get_space(dataset);
            EnsureValid(space, $"read dataspace '{datasetPath}'");
            if (H5S.get_simple_extent_ndims(space) != 2)
            {
                throw new InvalidDataException($"Reference candidate matrix has an invalid shape: {datasetPath}.");
            }

            var dimensions = new ulong[2];
            EnsureSuccess(H5S.get_simple_extent_dims(space, dimensions, null),
                $"read dimensions '{datasetPath}'");
            if (dimensions.Any(dimension => dimension > int.MaxValue))
            {
                throw new InvalidDataException($"Reference candidate matrix is too large: {datasetPath}.");
            }

            var values = new double[checked((int)dimensions[0]), checked((int)dimensions[1])];
            if (values.Length == 0) return values;
            var pin = GCHandle.Alloc(values, GCHandleType.Pinned);
            try
            {
                EnsureSuccess(H5D.read(dataset, H5T.NATIVE_DOUBLE, H5S.ALL, H5S.ALL,
                    H5P.DEFAULT, pin.AddrOfPinnedObject()), $"read '{datasetPath}'");
            }
            finally
            {
                pin.Free();
            }

            return values;
        }
        finally
        {
            if (space >= 0) H5S.close(space);
            H5D.close(dataset);
        }
    }

    private int ReadInt32(string datasetPath)
    {
        var value = new int[1];
        ReadScalar(datasetPath, H5T.NATIVE_INT32, value);
        return value[0];
    }

    private bool ReadBoolean(string datasetPath)
    {
        var value = new byte[1];
        ReadScalar(datasetPath, H5T.NATIVE_UCHAR, value);
        return value[0] != 0;
    }

    private void ReadScalar<T>(string datasetPath, long dataType, T[] value) where T : unmanaged
    {
        var dataset = OpenDataset(datasetPath);
        var pin = GCHandle.Alloc(value, GCHandleType.Pinned);
        try
        {
            EnsureSuccess(H5D.read(dataset, dataType, H5S.ALL, H5S.ALL,
                H5P.DEFAULT, pin.AddrOfPinnedObject()), $"read '{datasetPath}'");
        }
        finally
        {
            pin.Free();
            H5D.close(dataset);
        }
    }

    private string ReadString(string datasetPath)
    {
        var dataset = OpenDataset(datasetPath);
        var dataType = -1L;
        try
        {
            dataType = H5D.get_type(dataset);
            EnsureValid(dataType, $"read type '{datasetPath}'");
            var variable = H5T.is_variable_str(dataType);
            EnsureSuccess(variable, $"inspect string type '{datasetPath}'");
            if (variable > 0)
            {
                var pointers = new IntPtr[1];
                var pin = GCHandle.Alloc(pointers, GCHandleType.Pinned);
                try
                {
                    EnsureSuccess(H5D.read(dataset, dataType, H5S.ALL, H5S.ALL,
                        H5P.DEFAULT, pin.AddrOfPinnedObject()), $"read '{datasetPath}'");
                    return Marshal.PtrToStringUTF8(pointers[0]) ?? string.Empty;
                }
                finally
                {
                    pin.Free();
                    if (pointers[0] != IntPtr.Zero)
                    {
                        EnsureSuccess(H5.free_memory(pointers[0]), $"free '{datasetPath}'");
                    }
                }
            }

            var length = checked((int)H5T.get_size(dataType).ToInt64());
            var bytes = new byte[length];
            var fixedPin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try
            {
                EnsureSuccess(H5D.read(dataset, dataType, H5S.ALL, H5S.ALL,
                    H5P.DEFAULT, fixedPin.AddrOfPinnedObject()), $"read '{datasetPath}'");
            }
            finally
            {
                fixedPin.Free();
            }

            return Encoding.UTF8.GetString(bytes).TrimEnd('\0');
        }
        finally
        {
            if (dataType >= 0) H5T.close(dataType);
            H5D.close(dataset);
        }
    }

    private long OpenDataset(string datasetPath)
    {
        var dataset = H5D.open(file, datasetPath);
        EnsureValid(dataset, $"open '{datasetPath}'");
        return dataset;
    }

    private static void EnsureValid(long identifier, string operation)
    {
        if (identifier < 0) throw new IOException($"Native HDF5 failed to {operation}.");
    }

    private static void EnsureSuccess(int result, string operation)
    {
        if (result < 0) throw new IOException($"Native HDF5 failed to {operation}.");
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Hdf5IncrementalStageAppender.CloseFileChecked(
            file, $"close offline demod shard '{path}'", primaryException: null);
    }
}

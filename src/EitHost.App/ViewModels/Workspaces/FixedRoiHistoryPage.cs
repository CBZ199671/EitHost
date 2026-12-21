using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using EitHost.Core.Analysis;

namespace EitHost.App.ViewModels.Workspaces;

// Private, process-local scratch pages, never used for experiment files. The
// dimensions come from the in-memory page index, not from bytes on disk.
internal static class FixedRoiHistoryPage
{
    internal static int Write(Stream destination, FixedRoiTemporalSample[] samples)
    {
        var width = samples[0].MeanConductivity.Count;
        if (width == 0 || samples.Any(s => s.MeanConductivity.Count != width ||
            s.AreaWeights.Count != width || s.SelectedMeshCellCounts.Count != width ||
            s.MinConductivity is { } min && min.Count != width ||
            s.MaxConductivity is { } max && max.Count != width)) return 0;

        using var writer = new BinaryWriter(destination, Encoding.UTF8, leaveOpen: true);
        foreach (var sample in samples)
        {
            writer.Write(sample.FrameIndex);
            writer.Write(sample.BlockNumber);
            writer.Write(sample.CapturedAt.Ticks);
            writer.Write(sample.CapturedAt.Offset.Ticks);
            writer.Write(sample.QualityWeight);
            writer.Write(sample.ReferenceEpoch.HasValue);
            if (sample.ReferenceEpoch is { } epoch) writer.Write(epoch);
            writer.Write(sample.ReferenceLockKind);
            writer.Write(sample.MeasurementFlag is not null);
            if (sample.MeasurementFlag is { } flag) writer.Write(flag);
            writer.Write(sample.TrustedNeutral);
            WriteArray(writer, sample.MeanConductivity);
            WriteArray(writer, sample.AreaWeights);
            WriteArray(writer, sample.SelectedMeshCellCounts);
            writer.Write(sample.MinConductivity is not null);
            if (sample.MinConductivity is { } min) WriteArray(writer, min);
            writer.Write(sample.MaxConductivity is not null);
            if (sample.MaxConductivity is { } max) WriteArray(writer, max);
        }
        return width;
    }

    internal static FixedRoiTemporalSample[] Read(Stream source, int count, int width)
    {
        using var reader = new BinaryReader(source, Encoding.UTF8, leaveOpen: true);
        var samples = new FixedRoiTemporalSample[count];
        for (var i = 0; i < count; i++)
        {
            var index = reader.ReadInt32();
            var block = reader.ReadInt32();
            var time = new DateTimeOffset(reader.ReadInt64(), TimeSpan.FromTicks(reader.ReadInt64()));
            var quality = reader.ReadDouble();
            int? epoch = reader.ReadBoolean() ? reader.ReadInt32() : null;
            var kind = reader.ReadString();
            var flag = reader.ReadBoolean() ? reader.ReadString() : null;
            var neutral = reader.ReadBoolean();
            samples[i] = new FixedRoiTemporalSample(index, block, time, quality,
                ReadArray<double>(reader, width), ReadArray<double>(reader, width), ReadArray<int>(reader, width),
                epoch, kind, flag)
            {
                TrustedNeutral = neutral,
                MinConductivity = reader.ReadBoolean() ? ReadArray<double>(reader, width) : null,
                MaxConductivity = reader.ReadBoolean() ? ReadArray<double>(reader, width) : null
            };
        }
        if (reader.BaseStream.ReadByte() != -1) throw new InvalidDataException("ROI 网格临时记录长度不符。");
        return samples;
    }

    private static void WriteArray<T>(BinaryWriter writer, IReadOnlyList<T> values) where T : unmanaged
    {
        var array = values as T[] ?? values.ToArray();
        writer.Write(MemoryMarshal.AsBytes(array.AsSpan()));
    }

    private static T[] ReadArray<T>(BinaryReader reader, int width) where T : unmanaged
    {
        var values = new T[width];
        reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(values.AsSpan()));
        return values;
    }
}

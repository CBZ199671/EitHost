using System.Text.Json;
using EitHost.Core.Acquisition;
using EitHost.Core.Diagnostics.ElectrodeContact;
using EitHost.Core.Reconstruction;
using EitHost.Core.Storage.Hdf5;
using PureHDF;
using PureHDF.VOL.Native;

namespace EitHost.Core.Storage.Catalog;

public sealed record Pseudo3dReplayRound(int Round, ProcessingBlockCatalogRecord? Lower,
    ProcessingBlockCatalogRecord? Upper, DerivedArtifactCatalogRecord? Archive);

public sealed record Pseudo3dReplayLayer(Pseudo3dExperimentMember Member, Pseudo3dAcquisitionStamp? Stamp,
    double[] Voltage, RealtimeReconstructionResult? Reconstruction, int? ReferenceEpoch, string Status);

public sealed record Pseudo3dReplayFrame(int Round, Pseudo3dReplayLayer? Lower, Pseudo3dReplayLayer? Upper,
    Pseudo3dArchivedFrame? Volume, string Status);

/// <summary>Acquisition-round replay, independent of UI sampling and dynamic-Kalman disposition.</summary>
public sealed class Pseudo3dExperimentReplaySource
{
    private readonly DataRootLayout layout;
    private readonly Dictionary<Guid, ExperimentRunConfigRecord?> configs = [];
    private readonly Dictionary<int, List<DerivedArtifactCatalogRecord>> archives = [];
    private readonly Dictionary<(Guid, int, string), DerivedArtifactCatalogRecord> artifacts = [];
    private readonly GlobalReconstructionMeshStore meshes;
    private readonly Dictionary<string, ReconstructionMeshSnapshot> meshCache = [];

    public Pseudo3dExperimentReplaySource(DataRootLayout layout, ExperimentCatalog catalog, Guid groupId)
    {
        this.layout = layout;
        GroupId = groupId;
        Members = catalog.ListPseudo3dMembers().Where(member => member.GroupId == groupId).OrderBy(member => member.Slot).ToArray();
        if (Members.Count == 0) throw new InvalidDataException("伪三维组成员不存在。");
        var blocks = new Dictionary<int, Dictionary<int, ProcessingBlockCatalogRecord>>();
        foreach (var member in Members)
        {
            var run = catalog.GetRun(member.RunId) ?? throw new InvalidDataException("伪三维成员实验不存在。");
            if (run.Status is not (ExperimentCatalog.CompletedStatus or ExperimentCatalog.InterruptedStatus or ExperimentCatalog.FailedStatus))
                throw new InvalidOperationException("伪三维组尚未结束，请停止两套设备后回放。");
            configs[member.RunId] = catalog.GetRunConfig(member.RunId);
            blocks[member.Slot] = catalog.ListProcessingBlocks(member.RunId).ToDictionary(block => block.BlockNumber);
            foreach (var artifact in catalog.ListDerivedArtifacts(member.RunId))
            {
                if (artifact.Kind.StartsWith("pseudo3d:", StringComparison.Ordinal))
                {
                    // Changing height/layer count can compose the same acquired pair again.
                    // Keep every candidate until its HDF5 identity is checked on seek.
                    if (!archives.TryGetValue(artifact.BlockNumber, out var versions))
                        archives.Add(artifact.BlockNumber, versions = []);
                    versions.Add(artifact);
                }
                else artifacts[(member.RunId, artifact.BlockNumber, artifact.Kind)] = artifact;
            }
        }
        foreach (var versions in archives.Values)
            versions.Sort((a, b) => a.CreatedAt != b.CreatedAt
                ? b.CreatedAt.CompareTo(a.CreatedAt) : string.CompareOrdinal(b.Kind, a.Kind));
        Rounds = blocks.Values.SelectMany(map => map.Keys).Union(archives.Keys).Order()
            .Select(round => new Pseudo3dReplayRound(round, blocks.GetValueOrDefault(0)?.GetValueOrDefault(round),
                blocks.GetValueOrDefault(1)?.GetValueOrDefault(round), archives.GetValueOrDefault(round)?[0])).ToArray();
        meshes = new GlobalReconstructionMeshStore(layout, new DerivedArtifactHdf5Writer());
    }

    public Guid GroupId { get; }
    public IReadOnlyList<Pseudo3dExperimentMember> Members { get; }
    public IReadOnlyList<Pseudo3dReplayRound> Rounds { get; }
    public int ArchivedFrameCount => Rounds.Count(round => round.Archive is not null);

    public Pseudo3dReplayFrame ReadFrame(int index, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var round = Rounds[index];
        // Each read owns all handles and closes them before returning. A seek never holds a shard open.
        var lower = ReadLayer(0, round.Lower, token);
        var upper = ReadLayer(1, round.Upper, token);
        Pseudo3dArchivedFrame? volume = null;
        var status = "本轮未保存三维结果（参考准备、无合格配对或三维处理未完成）。";
        if (archives.TryGetValue(round.Round, out var candidates))
        {
            string? failure = null;
            foreach (var artifact in candidates)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (artifact.ExperimentRunId != lower?.Member.RunId ||
                        artifact.DatasetPath != "/pairs/" + artifact.Kind["pseudo3d:".Length..] + "/pseudo3d")
                        throw new InvalidDataException("三维归档与所选组/轮次/双层身份不一致。");
                    var saved = new Pseudo3dArchiveStore().Read(layout.ResolveArtifactPath(artifact.ArtifactPath), artifact.DatasetPath, token);
                    if (!Matches(saved.Metadata.Lower, lower, round.Lower) || !Matches(saved.Metadata.Upper, upper, round.Upper))
                        throw new InvalidDataException("三维归档与所选组/轮次/双层身份不一致。");
                    volume = saved;
                    status = string.IsNullOrEmpty(saved.Metadata.Warning) ? "已加载采集时保存的三维结果。" : saved.Metadata.Warning;
                    if (failure is not null) status = "较新存档不可用，已载入同轮较早的有效存档。" + status;
                    break;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failure ??= ex.Message;
                }
            }
            if (volume is null) status = $"三维结果不可用：{failure}";
        }
        return new(round.Round, lower, upper, volume, status);
    }

    private static bool Matches(Pseudo3dArchiveSource saved, Pseudo3dReplayLayer? layer, ProcessingBlockCatalogRecord? block) =>
        layer?.Stamp is { } stamp && block is not null && saved.TimeDivision is { } archived &&
        saved.RunId == layer.Member.RunId && saved.BlockNumber == block.BlockNumber &&
        saved.StartSampleIndex == block.SourceStartSampleIndex && saved.EndSampleIndex == block.SourceEndSampleIndex &&
        archived.SessionId == stamp.SessionId && archived.Slot == stamp.Slot && archived.Round == stamp.Round &&
        archived.Profile == stamp.Profile && archived.FrequencyTuningWord == stamp.FrequencyTuningWord &&
        archived.Qualified == stamp.Qualified && archived.CaptureStartedAt == stamp.CaptureStartedAt &&
        archived.TimingUncertaintyMilliseconds == stamp.TimingUncertaintyMilliseconds &&
        saved.AcquiredAt == stamp.SampleMidpoint &&
        (layer.Reconstruction is null || layer.ReferenceEpoch is null || layer.ReferenceEpoch == saved.ReferenceEpoch);

    private static void ValidateBlockIdentity(NativeFile file, string root, ProcessingBlockCatalogRecord block)
    {
        if (Guid.Parse(file.Dataset(root + "/metadata/run/experiment_run_id").Read<string>()) != block.ExperimentRunId ||
            file.Dataset(root + "/metadata/run/block_number").Read<int>() != block.BlockNumber ||
            file.Dataset(root + "/metadata/run/source_start_sample_index").Read<long>() != block.SourceStartSampleIndex ||
            file.Dataset(root + "/metadata/run/source_end_sample_index").Read<long>() != block.SourceEndSampleIndex)
            throw new InvalidDataException("采集块身份或样本范围不匹配。");
    }

    private Pseudo3dReplayLayer? ReadLayer(int slot, ProcessingBlockCatalogRecord? block, CancellationToken token)
    {
        var member = Members.SingleOrDefault(item => item.Slot == slot);
        if (member is null) return null;
        if (block is null) return new(member, null, [], null, null, "本轮缺少该设备数据。");
        Pseudo3dAcquisitionStamp? validatedStamp = null;
        double[] voltage = [];
        try
        {
            token.ThrowIfCancellationRequested();
            if (!artifacts.TryGetValue((member.RunId, block.BlockNumber, "demod"), out var artifact))
                return new(member, null, [], null, null, $"本轮解调未完成：{block.DemodStatus}");
            using var file = Hdf5FileAccess.OpenReplayShardWithRetry(layout.ResolveArtifactPath(artifact.ArtifactPath), token);
            var root = DataRootLayout.GetDerivedBlockRoot(block.BlockNumber);
            ValidateBlockIdentity(file, root, block);
            if (file.Dataset(root + "/metadata/stages/demod/complete").Read<int>() != 1)
                throw new InvalidDataException("解调数据尚未完整保存。");
            var stamp = JsonSerializer.Deserialize<Pseudo3dAcquisitionStamp>(file.Dataset(root + "/demod/time_division_json").Read<string>());
            if (stamp is null || stamp.SessionId != GroupId || stamp.Slot != slot || stamp.Round != block.BlockNumber)
                throw new InvalidDataException("采集组、设备层序或轮次不匹配。");
            validatedStamp = stamp;
            var flag = file.LinkExists(root + "/demod/measurement_flag")
                ? file.Dataset(root + "/demod/measurement_flag").Read<string>() : null;
            var measured = file.Dataset(root + "/demod/mean_amplitude_208").Read<double[]>();
            if (measured.Length != 208)
                throw new InvalidDataException("解调电压长度异常。");
            if (file.LinkExists(root + "/demod/trusted_count_208"))
            {
                var counts = file.Dataset(root + "/demod/trusted_count_208").Read<int[]>();
                measured = file.Dataset(root + "/demod/trusted_amplitude_208").Read<double[]>();
                if (counts.Length != 208 || measured.Length != 208) throw new InvalidDataException("部分解调数据长度异常。");
                for (var i = 0; i < counts.Length; i++)
                    if (counts[i] <= 0) measured[i] = double.NaN;
            }
            else if (!measured.All(double.IsFinite) && flag is null)
                throw new InvalidDataException("解调电压数值异常。");
            voltage = measured;
            if (!artifacts.TryGetValue((member.RunId, block.BlockNumber, "reconstruction"), out var reconArtifact))
            {
                var gap = ReplayMeasurementGap.Flag(block);
                var reason = gap is null ? block.ReconstructionStatus : ContactImagingPolicy.Describe(gap);
                var warning = gap == flag ? string.Empty : ContactImagingPolicy.Describe(flag);
                return new(member, stamp, voltage, null, null, $"{warning} 本轮无二维重构：{reason}".Trim());
            }
            if (!string.Equals(reconArtifact.ArtifactPath, artifact.ArtifactPath, StringComparison.OrdinalIgnoreCase))
            {
                using var reconstruction = Hdf5FileAccess.OpenReplayShardWithRetry(layout.ResolveArtifactPath(reconArtifact.ArtifactPath), token);
                ValidateBlockIdentity(reconstruction, root, block);
                return ReadReconstruction(reconstruction, root, member, stamp, voltage, flag);
            }
            return ReadReconstruction(file, root, member, stamp, voltage, flag);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new(member, validatedStamp, voltage, null, null, $"设备数据不可用：{ex.Message}");
        }
    }

    private Pseudo3dReplayLayer ReadReconstruction(NativeFile file, string root, Pseudo3dExperimentMember member,
        Pseudo3dAcquisitionStamp stamp, double[] voltage, string? flag)
    {
        var metadata = JsonSerializer.Deserialize<DerivedReconstructionMetadata>(file.Dataset(root + "/metadata/reconstruction_json").Read<string>())
            ?? throw new InvalidDataException("二维重构元数据缺失。");
        if (metadata.ProcessingMode != "realtime")
            return new(member, stamp, voltage, null, metadata.ReferenceEpoch, "二维结果来自离线处理，未混入实时采集回放。");
        if (metadata.MeshArtifactPath is null || metadata.MeshFingerprint is null)
            throw new InvalidDataException("二维网格索引缺失。");
        if (!meshCache.TryGetValue(metadata.MeshFingerprint, out var mesh))
        {
            mesh = meshes.Load(metadata.MeshArtifactPath, metadata.MeshFingerprint);
            meshCache.Add(metadata.MeshFingerprint, mesh);
        }
        var conductivity = file.Dataset(root + "/reconstruction/conductivity").Read<double[]>();
        if (file.Dataset(root + "/metadata/stages/reconstruction/complete").Read<int>() != 1 ||
            metadata.MeshIndexSchema != mesh.MeshIndexMetadata.MeshIndexSchema ||
            metadata.ParameterEntity != mesh.MeshIndexMetadata.ParameterEntity ||
            metadata.LogicalMeshFingerprint != mesh.MeshIndexMetadata.LogicalMeshFingerprint ||
            metadata.OrderedIndexFingerprint != mesh.MeshIndexMetadata.OrderedIndexFingerprint)
            throw new InvalidDataException("二维重构未完整保存或网格索引与归档不一致。");
        mesh.MeshIndexMetadata.ValidateForResult(mesh.NodeCoords, mesh.CellConnectivity, conductivity.Length, requireCanonical: true);
        if (!conductivity.All(double.IsFinite))
            throw new InvalidDataException("二维重构包含无效数值。");
        var config = configs[member.RunId];
        var result = new RealtimeReconstructionResult((int)stamp.Round, "", conductivity, mesh.NodeCoords, mesh.CellConnectivity,
            stamp.SampleMidpoint, TimeSpan.Zero, OutputPersisted: false,
            ReconstructionScaleStatus: config?.ReconstructionScaleStatus ?? ReconstructionScale.ModelRelative,
            ReconstructionScaleProvenance: config?.ReconstructionScaleProvenance ?? "recorded",
            MeshIndexMetadata: mesh.MeshIndexMetadata)
        { TimeDivision = stamp, AcquiredAt = stamp.SampleMidpoint, MeasurementFlag = flag };
        var warning = flag is null ? "" : $"{ContactImagingPolicy.Describe(flag)} · 仅供观察 · ";
        return new(member, stamp, voltage, result, metadata.ReferenceEpoch, $"{warning}已保存二维重构 · 参考 e{metadata.ReferenceEpoch}");
    }
}

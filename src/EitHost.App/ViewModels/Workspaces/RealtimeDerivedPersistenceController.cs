using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using EitHost.Core.Application.Realtime;
using EitHost.Core.Demodulation;
using EitHost.Core.Diagnostics;
using EitHost.Core.Diagnostics.ElectrodeContact;
using EitHost.Core.Reconstruction;
using EitHost.Core.Storage.Catalog;
using EitHost.Core.Storage.Frames;
using EitHost.Core.Storage.Hdf5;

namespace EitHost.App.ViewModels.Workspaces;

internal sealed class RealtimeDerivedPersistenceController : IAsyncDisposable
{
    private const int DerivedPersistenceQueueCapacity = 128;
    private const int MaxCatalogWriteBatch = 32;
    private static readonly TimeSpan CatalogWriteWindow = TimeSpan.FromMilliseconds(40);
    private const string LiveRevisionId = "live-v1";
    private static readonly JsonSerializerOptions EvidenceJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private readonly DataRootLayout dataLayout;
    private readonly ExperimentCatalog catalog;
    private readonly Lazy<IDisposable> catalogWriteSession;
    private readonly DerivedArtifactHdf5Writer writer;
    private readonly GlobalReconstructionMeshStore meshStore;
    private readonly ExperimentBackendExchangeArchiver backendExchangeArchiver;
    private readonly Action<string> diagnostic;
    private readonly Action<string> backendArchiveWarning;
    private readonly RealtimePersistenceQueue<DerivedPersistenceWork> derivedPersistenceQueue;
    // Only the persistence queue reads or mutates these short-lived batches.
    private readonly List<LiveCommitWork> liveCommits = [];
    private readonly List<TrustedNeutralEvidenceWork> trustedNeutralEvidence = [];
    private readonly Action<Guid>? requestStorageStop;
    private readonly SemaphoreSlim trustedNeutralAdmission = new(128, 128);
    private long lastCatalogFlushTimestamp = Stopwatch.GetTimestamp();
    private readonly Dictionary<Guid, int> outstandingLiveWrites = [];
    private long lastQueuePressureWarningTimestamp;
    private long lastPersistenceTimingTimestamp = Stopwatch.GetTimestamp();
    private readonly Dictionary<string, (long Count, long Ticks, long MaxTicks)> persistenceTimings = [];

    internal bool HasPendingLivePresentation(Guid runId)
    {
        lock (outstandingLiveWrites) return outstandingLiveWrites.ContainsKey(runId);
    }

    internal BoundReconstructionMesh? GetWorkerMesh() => meshStore.GetWorkerMesh();

    internal RealtimeDerivedPersistenceController(
        DataRootLayout dataLayout,
        ExperimentCatalog catalog,
        DerivedArtifactHdf5Writer writer,
        ExperimentBackendExchangeArchiver backendExchangeArchiver,
        Action<string> diagnostic,
        Action<string> backendArchiveWarning,
        Action<Guid>? requestStorageStop = null)
    {
        this.dataLayout = dataLayout ?? throw new ArgumentNullException(nameof(dataLayout));
        this.catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        catalogWriteSession = new Lazy<IDisposable>(this.catalog.OpenRealtimeWriteSession);
        this.writer = writer ?? throw new ArgumentNullException(nameof(writer));
        meshStore = new GlobalReconstructionMeshStore(this.dataLayout, this.writer);
        this.backendExchangeArchiver = backendExchangeArchiver ?? throw new ArgumentNullException(nameof(backendExchangeArchiver));
        ArgumentNullException.ThrowIfNull(diagnostic);
        ArgumentNullException.ThrowIfNull(backendArchiveWarning);
        this.diagnostic = GuardNotification(diagnostic, "diagnostic", static message => Trace.TraceWarning(message));
        this.backendArchiveWarning = GuardNotification(backendArchiveWarning, "operator warning", this.diagnostic);
        this.requestStorageStop = requestStorageStop is null ? null :
            GuardNotification(requestStorageStop, "storage stop", this.diagnostic);
        derivedPersistenceQueue = new RealtimePersistenceQueue<DerivedPersistenceWork>(
            DerivedPersistenceQueueCapacity,
            ProcessPersistenceWorkAsync,
            work => work.OnFailed?.Invoke(
                new IOException("Derived persistence queue failed before this write.")));
    }

    // Closing a window can detach its dispatcher while this queue still owns
    // records. A notification failure must not abort a write or another receipt.
    private static Action<T> GuardNotification<T>(Action<T> send, string label, Action<string> fallback) => value =>
    {
        try { send(value); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            try { fallback($"derived persistence {label} notification failed: {ex.Message}"); }
            catch (Exception handlerError) when (handlerError is not OutOfMemoryException)
            {
                // Even the diagnostic listener may already have shut down.
            }
        }
    };

    private async Task ProcessPersistenceWorkAsync(DerivedPersistenceWork work)
    {
        var started = Stopwatch.GetTimestamp();
        var executed = false;
        try
        {
            _ = catalogWriteSession.Value;
            try
            {
                catalog.CheckpointWalIfDue(DateTimeOffset.UtcNow);
            }
            catch (Exception ex)
            {
                diagnostic($"catalog WAL checkpoint failed: {ex.Message}");
            }

            await work.Execute().ConfigureAwait(false);
            executed = true;
            if (liveCommits.Count + trustedNeutralEvidence.Count >= MaxCatalogWriteBatch ||
                derivedPersistenceQueue.PendingCount <= 1 ||
                Stopwatch.GetElapsedTime(lastCatalogFlushTimestamp) >= CatalogWriteWindow)
            {
                FlushCatalogWrites();
            }
        }
        catch (Exception ex)
        {
            if (!executed)
            {
                work.OnFailed?.Invoke(ex);
            }

            foreach (var pending in liveCommits)
            {
                FailLiveCommit(pending, ex);
            }
            liveCommits.Clear();
            foreach (var pending in trustedNeutralEvidence)
            {
                FailTrustedNeutralEvidence(pending, ex);
            }
            trustedNeutralEvidence.Clear();
            throw;
        }
        finally
        {
            var elapsed = Stopwatch.GetTimestamp() - started;
            persistenceTimings.TryGetValue(work.Operation, out var timing);
            persistenceTimings[work.Operation] = (timing.Count + 1, timing.Ticks + elapsed, Math.Max(timing.MaxTicks, elapsed));
            if (Stopwatch.GetElapsedTime(lastPersistenceTimingTimestamp) >= TimeSpan.FromSeconds(5))
            {
                if (derivedPersistenceQueue.PendingCount >= DerivedPersistenceQueueCapacity / 2)
                {
                    var stages = string.Join("; ", persistenceTimings.Select(pair =>
                        FormattableString.Invariant($"{pair.Key}:n={pair.Value.Count},total_ms={pair.Value.Ticks * 1000.0 / Stopwatch.Frequency:F1},max_ms={pair.Value.MaxTicks * 1000.0 / Stopwatch.Frequency:F1}")));
                    diagnostic($"derived writer pressure pending={derivedPersistenceQueue.PendingCount} {stages}");
                }
                persistenceTimings.Clear();
                lastPersistenceTimingTimestamp = Stopwatch.GetTimestamp();
            }
        }
    }

    private void FlushCatalogWrites()
    {
        if (trustedNeutralEvidence.Count > 0)
        {
            catalog.RecordRealtimeRoiEvidence(
                trustedNeutralEvidence.Select(work => work.Evidence).ToArray());
            foreach (var group in trustedNeutralEvidence.GroupBy(work => work.Evidence.ExperimentRunId))
            {
                var manifest = catalog.GetPipelineManifest(group.Key);
                if (manifest is not null)
                {
                    EnsureLiveRevision(group.Key, LiveRevisionId, manifest.AlgorithmFingerprint,
                        group.Min(work => work.Evidence.ProcessedAt));
                }

                var state = group.First().State;
                if (Volatile.Read(ref state.DerivedMeshPersisted) == 0 || state.RoiGeometry is null)
                {
                    _ = AttachBoundMeshToRun(group.Key, group.First().Evidence.ProcessedAt, state);
                }
            }

            trustedNeutralAdmission.Release(trustedNeutralEvidence.Count);
            trustedNeutralEvidence.Clear();
        }

        if (liveCommits.Count > 0)
        {
            foreach (var group in liveCommits.GroupBy(work =>
                         (work.Commit.Frame.ExperimentRunId, work.Commit.Frame.RevisionId)))
            {
                catalog.AppendReconstructionLaneFrames(
                    group.Select(work => CreateLaneFrameRecord(work.Commit)).ToArray());
            }

            foreach (var work in liveCommits)
            {
                CompleteLiveWrite(work);
            }
            liveCommits.Clear();
        }

        lastCatalogFlushTimestamp = Stopwatch.GetTimestamp();
    }

    private bool CompleteLiveWrite(LiveCommitWork work, Exception? failure = null)
    {
        var id = work.Commit.Frame.ExperimentRunId;
        lock (outstandingLiveWrites)
        {
            // Continuations always run asynchronously. Observe failures here too
            // because the UI intentionally does not wait on an individual write.
            var completed = failure is null
                ? work.Completion.TrySetResult() : work.Completion.TrySetException(failure);
            if (!completed) return false;
            if (failure is not null) _ = work.Completion.Task.Exception;
            if (outstandingLiveWrites[id] == 1) outstandingLiveWrites.Remove(id);
            else outstandingLiveWrites[id]--;
            return true;
        }
    }

    private void FailLiveCommit(LiveCommitWork work, Exception exception)
    {
        if (!CompleteLiveWrite(work, exception)) return;
        diagnostic(
            $"{work.Commit.Frame.SetLabel} live replay index failed block={work.Commit.Frame.SourceBlockNumber}: {exception.Message}");
        backendArchiveWarning($"{work.Commit.Frame.SetLabel} 实时回放索引失败：{exception.Message}");
        requestStorageStop?.Invoke(work.Commit.Frame.ExperimentRunId);
    }

    private void FailTrustedNeutralEvidence(TrustedNeutralEvidenceWork work, Exception exception)
    {
        trustedNeutralAdmission.Release();
        diagnostic(
            $"{work.State.SetLabel} trusted-neutral ROI evidence failed block={work.Evidence.SourceBlockNumber}: {exception.Message}");
        requestStorageStop?.Invoke(work.Evidence.ExperimentRunId);
    }

    private static ReconstructionLaneFrameCatalogRecord CreateLaneFrameRecord(RealtimeLiveFrameCommit commit) =>
        new(
            commit.Frame.ExperimentRunId,
            ReconstructionLane.Live,
            commit.Frame.RevisionId,
            commit.Frame.SourceBlockNumber,
            1,
            string.Equals(commit.Presentation.OverlayDisposition, "neutral", StringComparison.Ordinal)
                ? ReconstructionFrameOutcome.Neutral
                : ReconstructionFrameOutcome.Reconstructed,
            commit.Frame.AcquiredAt,
            DateTimeOffset.UtcNow,
            commit.Frame.AlgorithmFingerprint,
            commit.Frame.ArtifactPath,
            commit.Frame.DatasetPath,
            commit.Frame.FinalWeightHash,
            commit.Frame.KalmanSessionId,
            commit.Frame.KalmanDisposition,
            JsonSerializer.Serialize(commit.Presentation, EvidenceJsonOptions),
            SourceStartSampleIndex: commit.Frame.SourceStartSampleIndex,
            SourceEndSampleIndex: commit.Frame.SourceEndSampleIndex,
            ResultHash: commit.Frame.ResultHash);

    internal async Task PersistDemodulatedBlockAsync(
        RealtimeImagingRunConfig config,
        RealtimeRunState state,
        RealtimeDemodulatedBlock block,
        RealtimeFrameDiagnosticPackage? diagnostics = null)
    {
        if (!config.PersistAllDemodulatedBlocks || !state.ExperimentCatalogRunStarted)
        {
            return;
        }

        var acquiredAt = CalculateBlockAcquiredAt(config, state, block);
        var processedAt = DateTimeOffset.UtcNow;
        await EnqueuePersistenceAsync(() =>
        {
            PersistDemodulatedBlock(config, state, block, config.PersistImagingFrames ? diagnostics : null, acquiredAt, processedAt);
            return Task.CompletedTask;
        }).ConfigureAwait(false);
    }

    internal async Task PersistPseudo3dAsync(Pseudo3dVisualizationPresentation presentation)
    {
        if (presentation.Volume is not { } volume ||
            presentation.LowerSource is not { } lower || presentation.UpperSource is not { } upper ||
            presentation.LowerContext?.State is not RealtimeRunState lowerState ||
            presentation.UpperContext?.State is not RealtimeRunState upperState ||
            lowerState.Config is not { PersistImagingFrames: true } lowerConfig ||
            upperState.Config is not { PersistImagingFrames: true } upperConfig ||
            !lowerState.ExperimentCatalogRunStarted || !upperState.ExperimentCatalogRunStarted)
            return;
        var lowerEpoch = presentation.LowerContext.ReferenceEpoch;
        var upperEpoch = presentation.UpperContext.ReferenceEpoch;
        var lowerGeneration = presentation.LowerContext.DynamicGeneration;
        var upperGeneration = presentation.UpperContext.DynamicGeneration;
        var lowerStartedAt = lowerState.ExperimentStartedAt;
        // Admission follows accepted independent 2D frames. The same FIFO has already
        // accepted their writes; no 2D HDF5 result is read back to compute this volume.
        await EnqueuePersistenceAsync(() =>
        {
            try
            {
                Pseudo3dArchiveSource Source(RealtimeImagingRunConfig config, LayeredPseudo3dSource source, int epoch, int generation)
                {
                    var block = catalog.GetProcessingBlock(config.ImagingRunId, source.Result.BlockNumber)
                        ?? throw new InvalidDataException("Pseudo-3D source block is missing from the catalog.");
                    var artifact = catalog.ListDerivedArtifacts(config.ImagingRunId, source.Result.BlockNumber)
                        .SingleOrDefault(item => item.Kind == "reconstruction")
                        ?? throw new InvalidDataException("Pseudo-3D source reconstruction was not persisted.");
                    return new(config.ImagingRunId, source.SetLabel, source.Result.BlockNumber,
                        block.SourceStartSampleIndex, block.SourceEndSampleIndex, source.AcquiredAt,
                        epoch, generation, artifact.ArtifactPath, artifact.DatasetPath) { TimeDivision = source.Result.TimeDivision };
                }
                var metadata = new Pseudo3dArchiveMetadata(
                    Source(lowerConfig, lower, lowerEpoch, lowerGeneration),
                    Source(upperConfig, upper, upperEpoch, upperGeneration),
                    presentation.ConfigurationGeneration, volume.Algorithm, volume.AlgorithmProvenance,
                    volume.ReconstructionScaleStatus, volume.ReconstructionScaleProvenance,
                    volume.NormalizedHeight, volume.DisplayLayerCount, presentation.ColorScale, presentation.Warning,
                    presentation.LockedColorScale?.Center, presentation.LockedColorScale?.Range);
                var directory = dataLayout.GetRunDirectory(lowerConfig.ImagingRunId, lowerStartedAt);
                var shard = (Math.Max(1, lower.Result.BlockNumber) - 1) / DataRootLayout.DerivedBlocksPerShard;
                var path = Path.Combine(directory, "pseudo3d", $"pseudo3d_{shard:D6}.h5");
                var locator = new Pseudo3dArchiveStore().Write(path, metadata, volume);
                catalog.RegisterDerivedArtifact(new DerivedArtifactCatalogRecord(
                    lowerConfig.ImagingRunId, lower.Result.BlockNumber, "pseudo3d:" + locator.Split('/')[2],
                    dataLayout.ToRelativeArtifactPath(path), locator, DateTimeOffset.UtcNow));
            }
            catch (Exception ex)
            {
                backendArchiveWarning($"伪三维关联保存失败：{ex.Message}");
                requestStorageStop?.Invoke(lowerConfig.ImagingRunId);
                requestStorageStop?.Invoke(upperConfig.ImagingRunId);
            }
            return Task.CompletedTask;
        }).ConfigureAwait(false);
    }

    internal async Task QueueTrustedNeutralEvidenceAsync(
        RealtimeNeutralRoiSample sample,
        RealtimeRunState state)
    {
        ArgumentNullException.ThrowIfNull(sample);
        ArgumentNullException.ThrowIfNull(state);
        var config = state.Config;
        if (config is null ||
            !config.PersistImagingFrames ||
            !state.ExperimentCatalogRunStarted ||
            sample.ReferenceEpoch is not > 0 ||
            string.IsNullOrWhiteSpace(sample.ReferenceLockKind))
        {
            return;
        }

        await trustedNeutralAdmission.WaitAsync(state.Cancellation.Token).ConfigureAwait(false);
        try
        {
            var evidence = new RealtimeRoiEvidenceCatalogRecord(
                config.ImagingRunId,
                LiveRevisionId,
                sample.BlockNumber,
                sample.ObservedAt,
                DateTimeOffset.UtcNow,
                RealtimeRoiEvidenceValueSource.TrustedNeutral,
                sample.QualityWeight,
                sample.ReferenceEpoch.Value,
                sample.ReferenceLockKind,
                sample.StartSampleIndex,
                sample.EndSampleIndex,
                ModelRelativeValue: 1.0);
            var work = new TrustedNeutralEvidenceWork(state, evidence);
            await EnqueuePersistenceAsync(
                () =>
                {
                    trustedNeutralEvidence.Add(work);
                    return Task.CompletedTask;
                },
                ex => FailTrustedNeutralEvidence(work, ex)).ConfigureAwait(false);
        }
        catch
        {
            // Admission failed: the queue never took ownership of this slot.
            trustedNeutralAdmission.Release();
            throw;
        }
    }

    private void PersistDemodulatedBlock(
        RealtimeImagingRunConfig config,
        RealtimeRunState state,
        RealtimeDemodulatedBlock block,
        RealtimeFrameDiagnosticPackage? diagnostics,
        DateTimeOffset acquiredAt,
        DateTimeOffset processedAt)
    {
        var processingRecord = CreateProcessingBlockRecord(config, block, acquiredAt, processedAt, "ready");
        try
        {
            var path = dataLayout.GetDerivedBlockPath(
                config.ImagingRunId, state.ExperimentStartedAt, block.BlockNumber);
            var demod = new DerivedDemodulatedBlockData(
                config.ImagingRunId, acquiredAt, processedAt, block);
            if (diagnostics is not null)
            {
                writer.WriteDemodulatedBlockWithDiagnostics(
                    path,
                    demod,
                    new DerivedFrameDiagnosticsData(
                        config.ImagingRunId,
                        block.StartSampleIndex,
                        block.EndSampleIndex,
                        acquiredAt,
                        processedAt,
                        diagnostics.Record,
                        diagnostics.PersistReplayDemodOverride));
            }
            else
            {
                writer.WriteDemodulatedBlock(path, demod);
            }

            var artifactPath = dataLayout.ToRelativeArtifactPath(path);
            catalog.RecordDemodulatedBlock(
                processingRecord,
                new DerivedArtifactCatalogRecord(
                    config.ImagingRunId, block.BlockNumber, "demod", artifactPath,
                    DataRootLayout.GetDerivedDatasetPath(block.BlockNumber, "/demod"), processedAt),
                diagnostics is null ? null : new DerivedArtifactCatalogRecord(
                    config.ImagingRunId, block.BlockNumber, "diagnostics", artifactPath,
                    DataRootLayout.GetDerivedDatasetPath(block.BlockNumber, "/diagnostics"), processedAt));
            Interlocked.Increment(ref state.DemodPersistedBlocks);
        }
        catch (Exception ex)
        {
            var failures = Interlocked.Increment(ref state.DemodPersistenceFailures);
            try
            {
                catalog.RecordDemodulatedBlock(
                    processingRecord with { DemodStatus = "failed", FailureMessage = ex.Message });
            }
            catch (Exception catalogError)
            {
                diagnostic($"{config.SetLabel} demod failure ledger failed block={block.BlockNumber}: {catalogError.Message}");
            }

            diagnostic($"{config.SetLabel} derived block persistence failed block={block.BlockNumber}: {ex.Message}");
            if (failures == 1)
            {
                backendArchiveWarning($"{config.SetLabel} 解调保存失败，正在停止采集：{ex.Message}");
                requestStorageStop?.Invoke(config.ImagingRunId);
            }
        }
    }

    internal async Task<RealtimePersistedLiveFrameEvidence?> PersistReconstructionResultAsync(
        RealtimeImagingRunConfig config,
        RealtimeRunState state,
        int referenceEpoch,
        RealtimeDemodulatedBlock block,
        RealtimeReconstructionResult result,
        double? imageQualityScore,
        IReadOnlyList<double> reference,
        IReadOnlyList<double> target,
        IReadOnlyList<double> measurementWeights,
        string weightPolicyVersion,
        RealtimeDynamicKalmanOptions? dynamicKalman,
        ReconstructionMeshReference meshReference)
    {
        if (!config.PersistImagingFrames || !state.ExperimentCatalogRunStarted)
        {
            return null;
        }

        var processedAt = DateTimeOffset.UtcNow;
        var persistenceReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var liveEvidence = CreateLiveEvidence(
            config,
            state,
            block,
            result,
            measurementWeights,
            dynamicKalman,
            referenceEpoch,
            processedAt,
            persistenceReady.Task);
        await EnqueuePersistenceAsync(
            () => PersistReconstructionResultCoreAsync(
                config,
                state,
                block,
                result,
                imageQualityScore,
                reference,
                target,
                measurementWeights,
                weightPolicyVersion,
                dynamicKalman,
                referenceEpoch,
                processedAt,
                liveEvidence,
                persistenceReady,
                meshReference),
            _ => persistenceReady.TrySetResult(false)).ConfigureAwait(false);
        return liveEvidence;
    }

    internal async Task<ReconstructionMeshReference> EnsureCanonicalMeshAsync(
        RealtimeImagingRunConfig config,
        RealtimeRunState state,
        RealtimeReconstructionResult result,
        DateTimeOffset observedAt)
    {
        var meshReference = await Task.Run(() => meshStore.Ensure(
            config.ImagingRunId,
            observedAt,
            result.NodeCoords,
            result.CellConnectivity,
            result.Conductivity.Length,
            result.GetMeshIndexMetadata())).ConfigureAwait(false);
        if (state.CanonicalMeshFingerprint is null)
        {
            state.CanonicalMeshFingerprint = meshReference.Fingerprint;
        }
        else if (!string.Equals(
                     state.CanonicalMeshFingerprint,
                     meshReference.Fingerprint,
                     StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Realtime reconstruction mesh changed within one run: " +
                $"{state.CanonicalMeshFingerprint} -> {meshReference.Fingerprint}.");
        }

        if (config.PersistAllDemodulatedBlocks && !config.PersistImagingFrames &&
            state.ExperimentCatalogRunStarted && Volatile.Read(ref state.DerivedMeshPersisted) == 0)
        {
            await RunInPersistenceQueueAsync(() => RegisterRunMesh(config, state, meshReference, observedAt))
                .ConfigureAwait(false);
        }
        return meshReference;
    }

    private void RegisterRunMesh(RealtimeImagingRunConfig config, RealtimeRunState state,
        ReconstructionMeshReference mesh, DateTimeOffset observedAt)
    {
        if (Volatile.Read(ref state.DerivedMeshPersisted) != 0) return;
        catalog.RegisterDerivedArtifact(new DerivedArtifactCatalogRecord(
            config.ImagingRunId, -1, "mesh", mesh.ArtifactPath, "/mesh", observedAt));
        Volatile.Write(ref state.DerivedMeshPersisted, 1);
    }

    private ReconstructionMeshSnapshot? AttachBoundMeshToRun(
        Guid experimentRunId,
        DateTimeOffset observedAt,
        RealtimeRunState? state = null)
    {
        var mesh = meshStore.TryLoadBound();
        if (mesh is null)
        {
            return null;
        }

        if (state?.CanonicalMeshFingerprint is { } currentFingerprint &&
            !string.Equals(currentFingerprint, mesh.Fingerprint, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Trusted-neutral canonical mesh changed within one run: " +
                $"{currentFingerprint} -> {mesh.Fingerprint}.");
        }

        catalog.RegisterDerivedArtifact(new DerivedArtifactCatalogRecord(
            experimentRunId,
            -1,
            "mesh",
            mesh.ArtifactPath,
            "/mesh",
            observedAt));
        if (state is not null)
        {
            state.CanonicalMeshFingerprint = mesh.Fingerprint;
            state.RoiGeometry ??= new RealtimeRoiGeometry(
                mesh.NodeCoords,
                mesh.CellConnectivity,
                mesh.MeshIndexMetadata);
            Interlocked.Exchange(ref state.DerivedMeshPersisted, 1);
        }

        return mesh;
    }

    private async Task PersistReconstructionResultCoreAsync(
        RealtimeImagingRunConfig config,
        RealtimeRunState state,
        RealtimeDemodulatedBlock block,
        RealtimeReconstructionResult result,
        double? imageQualityScore,
        IReadOnlyList<double> reference,
        IReadOnlyList<double> target,
        IReadOnlyList<double> measurementWeights,
        string weightPolicyVersion,
        RealtimeDynamicKalmanOptions? dynamicKalman,
        int referenceEpoch,
        DateTimeOffset processedAt,
        RealtimePersistedLiveFrameEvidence? liveEvidence,
        TaskCompletionSource<bool> persistenceReady,
        ReconstructionMeshReference meshReference)
    {
        if (!config.PersistImagingFrames || !state.ExperimentCatalogRunStarted)
        {
            persistenceReady.TrySetResult(false);
            return;
        }

        var acquiredAt = CalculateBlockAcquiredAt(config, state, block);
        var processingRecord = CreateProcessingBlockRecord(config, block, acquiredAt, processedAt, "ready");
        try
        {
            _ = dataLayout.EnsureDerivedDirectory(config.ImagingRunId, state.ExperimentStartedAt);
            if (!string.Equals(state.CanonicalMeshFingerprint, meshReference.Fingerprint, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"Persisted reconstruction mesh does not match the live run mesh: {state.CanonicalMeshFingerprint} / {meshReference.Fingerprint}.");
            }

            RegisterRunMesh(config, state, meshReference, processedAt);

            var path = dataLayout.GetDerivedBlockPath(
                config.ImagingRunId,
                state.ExperimentStartedAt,
                block.BlockNumber);
            writer.WriteReconstruction(
                path,
                new DerivedReconstructionData(
                    config.ImagingRunId,
                    block.BlockNumber,
                    block.StartSampleIndex,
                    block.EndSampleIndex,
                    acquiredAt,
                    processedAt,
                    result.Conductivity,
                    result.RawConductivity,
                    imageQualityScore,
                    result.WeightedSystemConditionNumber,
                    ReferenceEpoch: referenceEpoch > 0 ? referenceEpoch : null,
                    WeightPolicyVersion: weightPolicyVersion,
                    ReferenceVoltage208: reference.ToArray(),
                    TargetVoltage208: target.ToArray(),
                    MeasurementWeight208: measurementWeights.ToArray(),
                    DynamicKalmanSessionId: result.DynamicKalmanApplied ? dynamicKalman?.SessionId : null,
                    DynamicKalmanAction: result.DynamicKalmanAction,
                    DynamicKalmanNisPerDof: result.DynamicKalmanNisPerDof,
                    DynamicKalmanGainMean: result.DynamicKalmanGainMean,
                    DynamicKalmanVarianceInflation: result.DynamicKalmanVarianceInflation,
                    DynamicKalmanUpdateCount: result.DynamicKalmanUpdateCount,
                    DynamicKalmanTotalLatencyFrames: result.DynamicKalmanTotalLatencyFrames,
                    DynamicKalmanMode: result.DynamicKalmanMode,
                    DynamicKalmanFallback: result.DynamicKalmanFallback,
                    DynamicKalmanSolveMilliseconds: result.DynamicKalmanSolveMilliseconds,
                    ReconstructionBackendElapsedMilliseconds: result.BackendElapsed.TotalMilliseconds,
                    MeshFingerprint: meshReference.Fingerprint,
                    MeshArtifactPath: meshReference.ArtifactPath,
                    MeshIndexSchema: result.MeshIndexSchema,
                    ParameterEntity: result.ParameterEntity,
                    LogicalMeshFingerprint: result.LogicalMeshFingerprint,
                    OrderedIndexFingerprint: result.OrderedIndexFingerprint,
                    NeuralRealContrast: result.NeuralRealContrast,
                    NeuralImaginaryContrast: result.NeuralImaginaryContrast,
                    NeuralModelProvenance: result.NeuralModelProvenance,
                    ImaginaryAdmittivity: result.ImaginaryAdmittivity,
                    RawImaginaryAdmittivity: result.RawImaginaryAdmittivity));
            catalog.RecordReconstructionOutcome(
                processingRecord,
                "ready",
                processedAt,
                new DerivedArtifactCatalogRecord(
                    config.ImagingRunId,
                    block.BlockNumber,
                    "reconstruction",
                    dataLayout.ToRelativeArtifactPath(path),
                    DataRootLayout.GetDerivedDatasetPath(block.BlockNumber, "/reconstruction"),
                    processedAt));
            if (liveEvidence is not null)
            {
                EnsureLiveRevision(liveEvidence);
            }

            Interlocked.Increment(ref state.ReconstructionPersistedBlocks);
            ArchiveBackendExchangeDiagnostic(config, block, result);
            persistenceReady.TrySetResult(true);
        }
        catch (Exception ex)
        {
            persistenceReady.TrySetResult(false);
            Interlocked.Increment(ref state.ReconstructionPersistenceFailures);
            await RecordReconstructionFailureAsync(
                config,
                state,
                block,
                $"derived persistence failed: {ex.Message}").ConfigureAwait(false);
        }
    }

    internal Task CommitLivePresentationAsync(RealtimeLiveFrameCommit commit)
    {
        ArgumentNullException.ThrowIfNull(commit);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var work = new LiveCommitWork(commit, completion);
        var item = new DerivedPersistenceWork(
            async () =>
            {
                if (await commit.Frame.PersistenceReady.ConfigureAwait(false))
                {
                    liveCommits.Add(work);
                }
                else
                {
                    diagnostic(
                        $"{commit.Frame.SetLabel} live replay excluded block={commit.Frame.SourceBlockNumber}: reconstruction artifact was not persisted");
                    CompleteLiveWrite(work);
                }
            },
            ex => FailLiveCommit(work, ex));
        lock (outstandingLiveWrites)
        {
            var id = commit.Frame.ExperimentRunId;
            outstandingLiveWrites[id] = outstandingLiveWrites.GetValueOrDefault(id) + 1;
        }
        _ = EnqueueLiveCommitAsync();

        async Task EnqueueLiveCommitAsync()
        {
            try
            {
                // Reconstruction persistence was admitted before its live evidence was published.
                // Preserve that FIFO ordering and wait for space instead of treating pressure as failure.
                await EnqueuePersistenceAsync(item.Execute, item.OnFailed).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                FailLiveCommit(work, ex);
            }
        }

        return completion.Task;
    }

    internal async Task PublishLiveRevisionAsync(Guid experimentRunId, long rawDenominator)
    {
        try
        {
            await RunInPersistenceQueueAsync(() =>
            {
                FlushCatalogWrites();
                PublishLiveRevision(experimentRunId, rawDenominator);
            }).ConfigureAwait(false);
        }
        finally
        {
            // The caller has already ended the run and flushed the final UI presentation.
            // Even a failed queue must checkpoint catalog writes that did succeed.
            await Task.Run(CheckpointCatalogWalFinal).ConfigureAwait(false);
        }
    }

    private void PublishLiveRevision(Guid experimentRunId, long rawDenominator)
    {
        var revision = catalog.GetReconstructionRevision(
            experimentRunId, ReconstructionLane.Live, LiveRevisionId);
        if (revision?.IsPublished == true)
        {
            return;
        }

        var evidence = catalog.ListRealtimeRoiEvidence(experimentRunId, LiveRevisionId);
        if (evidence.Count > 0 &&
            AttachBoundMeshToRun(experimentRunId, evidence.Min(item => item.ProcessedAt)) is null)
        {
            diagnostic(
                $"run {experimentRunId:D} trusted-neutral ROI unavailable: canonical mesh binding missing; evidence retained");
        }

        if (revision is null)
        {
            if (evidence.Count == 0)
            {
                return;
            }

            var manifest = catalog.GetPipelineManifest(experimentRunId);
            if (manifest is null)
            {
                diagnostic($"run {experimentRunId:D} trusted-neutral live replay excluded: pipeline manifest missing");
                return;
            }

            EnsureLiveRevision(experimentRunId, LiveRevisionId,
                manifest.AlgorithmFingerprint, evidence.Min(item => item.ProcessedAt));
            revision = catalog.GetReconstructionRevision(
                experimentRunId, ReconstructionLane.Live, LiveRevisionId);
        }

        if (revision?.IsPublished == false)
        {
            catalog.PublishReconstructionRevision(
                experimentRunId,
                ReconstructionLane.Live,
                LiveRevisionId,
                Math.Max(0, rawDenominator),
                revision.TerminalOutcomeCount,
                DateTimeOffset.UtcNow);
        }
    }

    private void CheckpointCatalogWalFinal()
    {
        var checkpoint = catalog.CheckpointWal(truncate: true);
        if (checkpoint.Busy || checkpoint.CheckpointedPages < checkpoint.LogPages)
        {
            throw new IOException(
                $"Catalog WAL checkpoint incomplete: busy={checkpoint.Busy}, " +
                $"pages={checkpoint.CheckpointedPages}/{checkpoint.LogPages}.");
        }
    }

    private void EnsureLiveRevision(RealtimePersistedLiveFrameEvidence evidence) =>
        EnsureLiveRevision(
            evidence.ExperimentRunId,
            evidence.RevisionId,
            evidence.AlgorithmFingerprint,
            evidence.ProcessedAt);

    private void EnsureLiveRevision(
        Guid experimentRunId,
        string revisionId,
        string algorithmFingerprint,
        DateTimeOffset createdAt)
    {
        var existing = catalog.GetReconstructionRevision(
            experimentRunId,
            ReconstructionLane.Live,
            revisionId);
        if (existing is not null)
        {
            if (!string.Equals(
                    existing.AlgorithmFingerprint,
                    algorithmFingerprint,
                    StringComparison.Ordinal))
            {
                throw new InvalidDataException("Live reconstruction algorithm fingerprint changed within one run.");
            }

            return;
        }

        catalog.UpsertReconstructionRevision(new ReconstructionRevisionCatalogRecord(
            experimentRunId,
            ReconstructionLane.Live,
            revisionId,
            ReconstructionRevisionStatus.Staged,
            algorithmFingerprint,
            RawDenominator: 0,
            DemodDenominator: 0,
            TerminalOutcomeCount: 0,
            ReconstructedCount: 0,
            NeutralCount: 0,
            ExcludedCount: 0,
            EstimatedIncrementalBytes: 0,
            createdAt,
            createdAt));
    }

    private RealtimePersistedLiveFrameEvidence? CreateLiveEvidence(
        RealtimeImagingRunConfig config,
        RealtimeRunState state,
        RealtimeDemodulatedBlock block,
        RealtimeReconstructionResult result,
        IReadOnlyList<double> measurementWeights,
        RealtimeDynamicKalmanOptions? dynamicKalman,
        int referenceEpoch,
        DateTimeOffset processedAt,
        Task<bool> persistenceReady)
    {
        if (!config.EnableDynamicKalman ||
            !result.DynamicKalmanApplied ||
            result.DynamicKalmanFallback == true ||
            !string.Equals(result.DynamicKalmanAction, "update", StringComparison.Ordinal) ||
            dynamicKalman is null ||
            string.IsNullOrWhiteSpace(dynamicKalman.SessionId))
        {
            return null;
        }

        var path = dataLayout.GetDerivedBlockPath(
            config.ImagingRunId,
            state.ExperimentStartedAt,
            block.BlockNumber);
        var manifest = catalog.GetPipelineManifest(config.ImagingRunId);
        if (manifest is null)
        {
            diagnostic($"{config.SetLabel} live replay excluded block={block.BlockNumber}: pipeline manifest missing");
            return null;
        }

        try
        {
            _ = ReconstructionPipelineManifestCodec.ReadPayload(manifest);
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
        {
            diagnostic($"{config.SetLabel} live replay excluded block={block.BlockNumber}: {ex.Message}");
            return null;
        }

        return new RealtimePersistedLiveFrameEvidence(
            config.SetLabel,
            config.ImagingRunId,
            LiveRevisionId,
            block.BlockNumber,
            block.StartSampleIndex,
            block.EndSampleIndex,
            CalculateBlockAcquiredAt(config, state, block),
            processedAt,
            manifest.AlgorithmFingerprint,
            dataLayout.ToRelativeArtifactPath(path),
            DataRootLayout.GetDerivedDatasetPath(block.BlockNumber, "/reconstruction/conductivity"),
            HashDoubles(measurementWeights),
            HashDoubles(result.Conductivity),
            dynamicKalman.SessionId,
            "updated",
            referenceEpoch,
            persistenceReady);
    }

    private static string HashDoubles(IReadOnlyList<double> values)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> buffer = stackalloc byte[sizeof(long)];
        foreach (var value in values)
        {
            BinaryPrimitives.WriteInt64LittleEndian(buffer, BitConverter.DoubleToInt64Bits(value));
            hash.AppendData(buffer);
        }

        return "sha256:" + Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    internal Task QueueMeasurementGapAsync(
        RealtimeImagingRunConfig config, RealtimeRunState state, RealtimeDemodulatedBlock block)
    {
        if (!config.PersistImagingFrames || !state.ExperimentCatalogRunStarted ||
            state.ReferenceEpoch <= 0 || state.ReferenceIsProvisional || state.ReferenceInvalidated ||
            block.MeasurementFlag is not (ContactImagingPolicy.Missing or ContactImagingPolicy.GlobalSpike))
            return Task.CompletedTask;

        // Centered filtering may reject an older block whose demodulation was
        // already saved. Only this explicit gap gets a reason, never a busy skip.
        var processed = DateTimeOffset.UtcNow;
        var record = CreateProcessingBlockRecord(config, block, CalculateBlockAcquiredAt(config, state, block),
            processed, "pending");
        var reason = block.MeasurementFlag;
        return EnqueuePersistenceAsync(() =>
        {
            catalog.RecordReconstructionOutcome(record, "not_applicable", processed, failureMessage: reason);
            return Task.CompletedTask;
        }, ex => diagnostic($"{config.SetLabel} ROI gap ledger failed block={record.BlockNumber}: {ex.Message}"));
    }

    internal Task RecordReconstructionFailureAsync(
        RealtimeImagingRunConfig config,
        RealtimeRunState state,
        RealtimeDemodulatedBlock block,
        string error)
    {
        if (!config.PersistImagingFrames || !state.ExperimentCatalogRunStarted)
        {
            return Task.CompletedTask;
        }

        try
        {
            var processedAt = DateTimeOffset.UtcNow;
            var acquiredAt = CalculateBlockAcquiredAt(config, state, block);
            catalog.RecordReconstructionOutcome(
                CreateProcessingBlockRecord(config, block, acquiredAt, processedAt, "ready"),
                "failed",
                processedAt,
                failureMessage: error);
        }
        catch (Exception ex)
        {
            diagnostic($"{config.SetLabel} reconstruction failure ledger failed block={block.BlockNumber}: {ex.Message}");
        }

        return Task.CompletedTask;
    }

    internal async Task PersistReferenceCandidatesAsync(
        RealtimeImagingRunConfig config,
        RealtimeRunState state,
        RealtimeDemodulatedBlock block,
        IReadOnlyList<ImagingReferenceCandidateRecord> candidates)
    {
        if (candidates.Count == 0 || !state.ExperimentCatalogRunStarted)
        {
            return;
        }

        await EnqueuePersistenceAsync(
            () => PersistReferenceCandidatesCoreAsync(config, state, block, candidates)).ConfigureAwait(false);
    }

    private Task PersistReferenceCandidatesCoreAsync(
        RealtimeImagingRunConfig config,
        RealtimeRunState state,
        RealtimeDemodulatedBlock block,
        IReadOnlyList<ImagingReferenceCandidateRecord> candidates)
    {
        if (candidates.Count == 0 || !state.ExperimentCatalogRunStarted)
        {
            return Task.CompletedTask;
        }

        try
        {
            var createdAt = DateTimeOffset.UtcNow;
            var acquiredAt = CalculateBlockAcquiredAt(config, state, block);
            var path = dataLayout.GetDerivedBlockPath(
                config.ImagingRunId,
                state.ExperimentStartedAt,
                block.BlockNumber);
            writer.WriteReferenceCandidates(
                path,
                new DerivedReferenceCandidateBlockData(
                    config.ImagingRunId,
                    block.BlockNumber,
                    block.StartSampleIndex,
                    block.EndSampleIndex,
                    acquiredAt,
                    createdAt,
                    candidates));
            catalog.RegisterDerivedArtifact(new DerivedArtifactCatalogRecord(
                config.ImagingRunId,
                block.BlockNumber,
                "reference_candidates",
                dataLayout.ToRelativeArtifactPath(path),
                DataRootLayout.GetDerivedDatasetPath(block.BlockNumber, "/candidates"),
                createdAt));
        }
        catch (Exception ex)
        {
            diagnostic($"{config.SetLabel} reference candidate persistence failed block={block.BlockNumber}: {ex.Message}");
        }

        return Task.CompletedTask;
    }

    internal Task DrainAsync() => RunInPersistenceQueueAsync(FlushCatalogWrites);

    private async Task RunInPersistenceQueueAsync(Action action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await EnqueuePersistenceAsync(
            () =>
            {
                action();
                completion.TrySetResult();
                return Task.CompletedTask;
            },
            ex => completion.TrySetException(ex)).ConfigureAwait(false);
        await completion.Task.ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await derivedPersistenceQueue.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await Task.Run(CheckpointCatalogWalFinal).ConfigureAwait(false);
            }
            finally
            {
                if (catalogWriteSession.IsValueCreated)
                {
                    catalogWriteSession.Value.Dispose();
                }
            }
        }
    }

    internal void PersistReferenceEpoch(
        RealtimeImagingRunConfig config,
        RealtimeRunState state,
        EcdCwrRobustReference reference)
    {
        if (!state.ExperimentCatalogRunStarted ||
            state.ReferenceEpoch <= 0 ||
            state.ReferenceStartSampleIndex < 0 ||
            state.ReferenceDemodulation is null)
        {
            return;
        }

        var epoch = new ImagingReferenceEpochRecord(
            config.ImagingRunId,
            state.ReferenceEpoch,
            state.ReferenceBlockNumber,
            state.ReferenceLockedAt,
            reference.FrameCount,
            reference.RejectedFrameCount,
            reference.Voltage208.ToArray(),
            reference.FullReal256.ToArray(),
            reference.FullImaginary256.ToArray(),
            reference.NoiseModel?.GlobalScoreThreshold,
            state.ReferenceDemodulation.EstimatedWindowSamples,
            state.ReferenceDemodulation.UniformOffsetSamples,
            state.ReferenceDemodulation.RotationStartChannelOneBased,
            state.ReferenceDemodulation.RotationDirection,
            config.DacSettings.ActualFrequencyHz,
            config.DacSettings.Gain,
            config.PgaGain,
            state.ActiveReferenceLockKind,
            reference.CommonScaleNormalized,
            reference.CommonScaleNormalizationPolicy,
            reference.MedianInputCommonScale,
            ReferenceScalePolicy: config.ReferenceScalePolicy,
            SourceCandidateIds: state.ActiveReferenceWindow?.SourceCandidateIds.ToArray(),
            SelectedWindowStartedAt: state.ActiveReferenceWindow?.StartedAt,
            SelectedWindowEndedAt: state.ActiveReferenceWindow?.EndedAt,
            EffectiveReferenceAt: state.ActiveReferenceWindow?.EffectiveReferenceAt,
            SelectedWindowDriftPerMinute: state.ActiveReferenceWindow?.DriftPerMinute,
            SelectedWindowGapCount: state.ActiveReferenceWindow?.GapCount ?? 0,
            SelectedWindowSaturationCount: state.ActiveReferenceWindow?.SaturationCount ?? 0,
            SelectedWindowContactEvidence: state.StartupDegradedReference is { } startup
                ? ContactImagingPolicy.Flag(null, startup)
                : state.ActiveReferenceWindow?.ContactEvidence,
            NoiseEstimationPolicy: reference.NoiseModel?.NoiseEstimationPolicy ?? "unavailable",
            ActionGroupId: state.ActiveReferenceActionGroupId,
            CommonActionAt: state.ActiveReferenceCommonActionAt,
            WindowSkewMilliseconds: state.ActiveReferenceWindowSkewMilliseconds,
            SwitchSkewMilliseconds: state.ActiveReferenceSwitchSkewMilliseconds,
            SynchronizedSetCount: state.ActiveReferenceSynchronizedSetCount,
            LockedStartSampleIndex: state.ReferenceStartSampleIndex,
            NoisePrecisionWeight208: reference.NoiseModel?.PrecisionWeight208.ToArray());
        try
        {
            var createdAt = DateTimeOffset.UtcNow;
            var directory = dataLayout.EnsureDerivedDirectory(config.ImagingRunId, state.ExperimentStartedAt);
            var path = Path.Combine(directory, $"reference_{epoch.ReferenceEpoch:D4}.h5");
            writer.WriteReferenceEpoch(path, epoch);
            catalog.RegisterReferenceEpoch(new ExperimentReferenceEpochCatalogRecord(
                config.ImagingRunId,
                epoch.ReferenceEpoch,
                epoch.LockedBlockNumber,
                epoch.LockedAt,
                epoch.LockKind,
                dataLayout.ToRelativeArtifactPath(path),
                "/reference",
                createdAt,
                state.ReferenceStartSampleIndex));
        }
        catch (Exception ex)
        {
            diagnostic($"{config.SetLabel} reference epoch persistence failed e{epoch.ReferenceEpoch}: {ex.Message}");
        }
    }

    internal static DateTimeOffset CalculateBlockAcquiredAt(
        RealtimeImagingRunConfig config,
        RealtimeRunState state,
        RealtimeDemodulatedBlock block)
    {
        if (block.TimeDivision is { } slot) return slot.SampleMidpoint;
        var startedAt = state.ExperimentStartedAt == default
            ? DateTimeOffset.UtcNow
            : state.ExperimentStartedAt;
        return state.CalculateAcquiredAt(
            startedAt,
            block.StartSampleIndex,
            config.AcquisitionSettings.SampleRateHz);
    }

    private void ArchiveBackendExchangeDiagnostic(
        RealtimeImagingRunConfig config,
        RealtimeDemodulatedBlock block,
        RealtimeReconstructionResult result)
    {
        if (!config.RetainBackendExchange || !result.OutputPersisted)
        {
            return;
        }

        try
        {
            var run = catalog.GetRun(config.ImagingRunId)
                ?? throw new InvalidOperationException(
                    $"Experiment run {config.ImagingRunId:D} is missing from the canonical catalog.");
            var archivedPath = backendExchangeArchiver.Archive(
                    config.ImagingRunId,
                    run.RunDirectory,
                    block.BlockNumber,
                    result.OutputHdf5Path,
                    result.CompletedAt);
            diagnostic($"{config.SetLabel} backend diagnostic archived block={block.BlockNumber}: {archivedPath}");
        }
        catch (Exception ex)
        {
            backendArchiveWarning(
                $"{config.SetLabel} 后端诊断归档失败（规范重构结果已保存）：{ex.Message}");
        }
    }

    private static ProcessingBlockCatalogRecord CreateProcessingBlockRecord(
        RealtimeImagingRunConfig config,
        RealtimeDemodulatedBlock block,
        DateTimeOffset acquiredAt,
        DateTimeOffset processedAt,
        string demodStatus) =>
        new(
            config.ImagingRunId,
            block.BlockNumber,
            block.StartSampleIndex,
            block.EndSampleIndex,
            acquiredAt,
            processedAt,
            demodStatus,
            QualityWeight: block.QualityWeight,
            AcceptedFrameCount: block.AcceptedFrameCount,
            RejectedFrameCount: block.RejectedFrameCount);

    private async Task EnqueuePersistenceAsync(Func<Task> work, Action<Exception>? onFailed = null,
        [CallerMemberName] string operation = "unknown")
    {
        var item = new DerivedPersistenceWork(work, onFailed, operation);
        if (!derivedPersistenceQueue.TryEnqueue(item))
        {
            // Sustained pressure must not flood the UI and diagnostic writer per block.
            var now = Stopwatch.GetTimestamp();
            var previous = Volatile.Read(ref lastQueuePressureWarningTimestamp);
            if ((previous == 0 || Stopwatch.GetElapsedTime(previous, now) >= TimeSpan.FromSeconds(5)) &&
                Interlocked.CompareExchange(ref lastQueuePressureWarningTimestamp, now, previous) == previous)
            {
                backendArchiveWarning("保存队列已满，等待磁盘写入；已接收数据继续保存。");
            }
            await derivedPersistenceQueue.EnqueueAsync(item).ConfigureAwait(false);
        }
    }

    private sealed record DerivedPersistenceWork(Func<Task> Execute, Action<Exception>? OnFailed, string Operation = "unknown");
    private sealed record LiveCommitWork(RealtimeLiveFrameCommit Commit, TaskCompletionSource Completion);
    private sealed record TrustedNeutralEvidenceWork(
        RealtimeRunState State,
        RealtimeRoiEvidenceCatalogRecord Evidence);

}

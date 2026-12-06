using System.IO;
using EitHost.Core.Application.Realtime;
using EitHost.Core.Storage.Catalog;

namespace EitHost.App;

internal sealed class RealtimeDiagnosticSink
{
    private readonly object gate = new();
    private readonly DataRootLayout layout;
    private readonly ExperimentCatalog catalog;
    private readonly string globalLogPath;
    private readonly Dictionary<Guid, string> activeRunLogPaths = [];
    private readonly RealtimePersistenceQueue<Action> writes;
    private int droppedMessages;
    private bool completing;
    internal string GlobalLogPath => globalLogPath;

    internal RealtimeDiagnosticSink(
        DataRootLayout layout,
        ExperimentCatalog catalog,
        string? globalLogPath = null)
    {
        this.layout = layout ?? throw new ArgumentNullException(nameof(layout));
        this.catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        this.globalLogPath = string.IsNullOrWhiteSpace(globalLogPath)
            ? layout.ResolveArtifactPath(Path.Combine("diagnostics", "realtime-startup.log"))
            : Path.GetFullPath(globalLogPath);
        writes = new RealtimePersistenceQueue<Action>(256, write =>
        {
            int dropped;
            lock (gate)
            {
                dropped = droppedMessages;
                droppedMessages = 0;
            }

            if (dropped > 0)
            {
                GlobalExceptionDiagnostics.RecordRealtimeMessage(
                    $"诊断写盘队列已满，跳过 {dropped} 条日志。", this.globalLogPath);
            }

            write();
            return Task.CompletedTask;
        });
    }

    internal void BeginRun(Guid experimentRunId, string runRelativeDirectory)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(experimentRunId, Guid.Empty);
        var runLogPath = layout.GetRealtimeDiagnosticPath(runRelativeDirectory);
        lock (gate)
        {
            activeRunLogPaths[experimentRunId] = runLogPath;
        }
    }

    internal void EndRun(Guid experimentRunId)
    {
        lock (gate)
        {
            activeRunLogPaths.Remove(experimentRunId);
        }
    }

    internal void Record(string message)
    {
        var recordedAt = DateTimeOffset.Now;
        string[] runLogPaths;
        lock (gate)
        {
            runLogPaths = activeRunLogPaths.Values
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        Enqueue(() =>
        {
            GlobalExceptionDiagnostics.RecordRealtimeMessage(message, globalLogPath, recordedAt: recordedAt);
            foreach (var runLogPath in runLogPaths)
            {
                GlobalExceptionDiagnostics.RecordRealtimeMessage(message, runLogPath, recordedAt: recordedAt);
            }
        });
    }

    internal void RecordForRun(Guid experimentRunId, string message)
    {
        var recordedAt = DateTimeOffset.Now;
        string? activePath;
        lock (gate)
        {
            activeRunLogPaths.TryGetValue(experimentRunId, out activePath);
        }

        Enqueue(() =>
        {
            GlobalExceptionDiagnostics.RecordRealtimeMessage(message, globalLogPath, recordedAt: recordedAt);
            var runLogPath = activePath ?? GetRunLogPath(experimentRunId);
            if (runLogPath is not null)
            {
                GlobalExceptionDiagnostics.RecordRealtimeMessage(message, runLogPath, recordedAt: recordedAt);
            }
        });
    }

    internal Task CompleteAsync()
    {
        lock (gate)
        {
            completing = true;
        }

        return writes.CompleteAsync();
    }

    private void Enqueue(Action write)
    {
        lock (gate)
        {
            if (!completing && !writes.TryEnqueue(write))
            {
                droppedMessages++;
            }
        }
    }

    private string? GetRunLogPath(Guid experimentRunId)
    {
        try
        {
            var run = catalog.GetRun(experimentRunId);
            return run is null ? null : layout.GetRealtimeDiagnosticPath(run.RunDirectory);
        }
        catch (Exception ex) when (!GlobalExceptionDiagnostics.IsFatal(ex))
        {
            GlobalExceptionDiagnostics.Record(
                "run-diagnostic-path",
                ex,
                logPath: globalLogPath);
            return null;
        }
    }
}

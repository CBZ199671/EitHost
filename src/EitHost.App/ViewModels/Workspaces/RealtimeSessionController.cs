using System.Collections.Concurrent;
using EitHost.Core.Application.Realtime;

namespace EitHost.App.ViewModels.Workspaces;

internal sealed class RealtimeSessionController : IDisposable
{
    // Shutdown and sleep requests can overlap UI completion of one of the runs.
    private readonly ConcurrentDictionary<string, RealtimeRunState> states =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> activeSetLabels =
        new(StringComparer.OrdinalIgnoreCase);
    private volatile CancellationTokenSource? lastCancellation;
    private volatile Task? lastTask;
    private volatile bool disposed;

    internal IReadOnlyCollection<RealtimeRunState> States => [.. states.Values];
    internal event Action<RealtimeRunState>? StateCompleted;

    internal int ActiveSetCount => activeSetLabels.Count;

    internal bool IsAnyActive =>
        states.Values.Any(state => state.IsActive)
        || lastTask is { IsCompleted: false };

    internal bool HasUnfinishedTask => lastTask is { IsCompleted: false };

    internal Task? LastTask => lastTask;

    internal bool IsSetActive(string setLabel) => activeSetLabels.ContainsKey(setLabel);

    internal bool TryGetState(string setLabel, out RealtimeRunState state) =>
        states.TryGetValue(setLabel, out state!);

    internal RealtimeRunState CreateState(
        string setLabel,
        Action<RealtimeRunState> runSnapshotChanged,
        Action<ReferenceReconstructionSnapshot> referenceSnapshotChanged)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(setLabel);
        ArgumentNullException.ThrowIfNull(runSnapshotChanged);
        ArgumentNullException.ThrowIfNull(referenceSnapshotChanged);

        if (states.TryGetValue(setLabel, out var existing) && existing.IsActive)
        {
            throw new InvalidOperationException($"{setLabel} 实时成像已经在运行。");
        }
        if (existing is not null) Complete(existing);

        var state = new RealtimeRunState(setLabel);
        state.RunCoordinator.EventPublished += _ => runSnapshotChanged(state);
        state.ReferenceSnapshotChanged += referenceSnapshotChanged;
        if (!states.TryAdd(setLabel, state))
        {
            state.RunCoordinator.Dispose();
            throw new InvalidOperationException($"{setLabel} 实时成像已经在运行。");
        }
        lastCancellation = state.Cancellation;
        return state;
    }

    internal Task Start(
        RealtimeRunState state,
        Func<CancellationToken, Task> runLoop)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(runLoop);
        if (!states.TryGetValue(state.SetLabel, out var registered)
            || !ReferenceEquals(registered, state))
        {
            throw new InvalidOperationException($"{state.SetLabel} 实时状态未登记到当前会话控制器。");
        }

        state.Task = state.RunCoordinator.Start(runLoop);
        activeSetLabels[state.SetLabel] = 0;
        lastCancellation = state.Cancellation;
        lastTask = state.Task;
        return state.Task;
    }

    internal RealtimeStopRequest RequestStop(string? setLabel)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var selectedStates = GetStatesToStop(setLabel);
        var newlyRequested = new List<RealtimeRunState>(selectedStates.Count);
        foreach (var state in selectedStates)
        {
            if (state.IsStopRequested)
            {
                continue;
            }

            state.RequestStop();
            newlyRequested.Add(state);
        }

        var legacyCancellationRequested = false;
        if (setLabel is null && states.IsEmpty
            && lastCancellation is { } legacy
            && lastTask is { IsCompleted: false })
        {
            legacy.Cancel();
            legacyCancellationRequested = true;
        }

        return new RealtimeStopRequest(selectedStates, newlyRequested, legacyCancellationRequested);
    }

    internal bool StopForSystemSleep()
    {
        var running = GetStatesToStop(null).Where(state => !state.IsStopRequested).ToArray();
        if (running.Length == 0) return false;
        // Mark both layers before cancelling either one. Never join samples across sleep.
        foreach (var state in running) state.InterruptedBySleep = true;
        foreach (var state in running) state.RequestStop();
        return true;
    }

    internal IReadOnlyList<RealtimeRunState> GetStatesToStop(string? setLabel)
    {
        // Only an explicit stop-all may broaden the request to other runs.
        if (setLabel is null)
            return states.Values.Where(state => state.IsActive).ToArray();
        if (!states.TryGetValue(setLabel, out var selected) || !selected.IsActive)
            return [];
        if (selected.Config?.TimeDivisionGroup is not { } group)
            return [selected];
        return states.Values.Where(state => state.IsActive && state.Config?.TimeDivisionGroup == group).ToArray();
    }

    internal bool Complete(RealtimeRunState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (!states.TryRemove(new KeyValuePair<string, RealtimeRunState>(state.SetLabel, state)))
        {
            return false;
        }

        activeSetLabels.TryRemove(state.SetLabel, out _);
        if (ReferenceEquals(state.Task, lastTask))
        {
            lastCancellation = null;
            lastTask = null;
        }

        state.RunCoordinator.Dispose();
        StateCompleted?.Invoke(state);
        return true;
    }

    internal void MarkLoopStopped(string setLabel)
    {
        activeSetLabels.TryRemove(setLabel, out _);
    }

    internal IReadOnlyList<Task> GetTrackedTasks()
    {
        var tasks = states.Values
            .Select(state => state.Task)
            .Where(task => task is not null)
            .Cast<Task>()
            .ToArray();
        return tasks.Length == 0 && lastTask is { } last ? [last] : tasks;
    }

    internal void ClearFailedStart()
    {
        var unstartedStates = states.Values
            .Where(state => state.Task is null)
            .ToArray();
        foreach (var state in unstartedStates)
        {
            if (!states.TryRemove(new KeyValuePair<string, RealtimeRunState>(state.SetLabel, state))) continue;
            state.RunCoordinator.Dispose();
            activeSetLabels.TryRemove(state.SetLabel, out _);
            if (ReferenceEquals(state.Cancellation, lastCancellation))
            {
                lastCancellation = null;
            }
        }

        if (lastTask is { IsCompleted: true })
        {
            lastTask = null;
        }
    }

    internal void SetLegacyTask(CancellationTokenSource cancellation, Task task)
    {
        ArgumentNullException.ThrowIfNull(cancellation);
        ArgumentNullException.ThrowIfNull(task);
        lastCancellation = cancellation;
        lastTask = task;
    }

    internal void RegisterStateForTest(RealtimeRunState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (!states.TryAdd(state.SetLabel, state)) throw new ArgumentException(nameof(state));
    }

    internal void MarkSetActiveForTest(string setLabel)
    {
        activeSetLabels[setLabel] = 0;
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        var currentStates = states.Values.ToArray();
        foreach (var state in currentStates)
        {
            state.RequestStop();
            if (state.Task is null or { IsCompleted: true })
                state.RunCoordinator.Dispose();
        }

        if (currentStates.Length == 0)
        {
            lastCancellation?.Cancel();
        }

        lastCancellation = null;
        lastTask = null;
        states.Clear();
        activeSetLabels.Clear();
    }
}

internal sealed record RealtimeStopRequest(
    IReadOnlyList<RealtimeRunState> States,
    IReadOnlyList<RealtimeRunState> NewlyRequestedStates,
    bool LegacyCancellationRequested);

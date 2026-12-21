using System.Windows.Threading;

namespace EitHost.App.ViewModels.Workspaces;

internal sealed class RealtimePreviewPump(
    Func<Dispatcher?> getDispatcher,
    Func<bool> hasActiveSets,
    Action flush,
    Action<string> diagnostic,
    TimeSpan interval) : IDisposable
{
    private DispatcherTimer? timer;
    private int flushScheduled;
    private int running;
    private int disposed;

    internal void Start()
    {
        if (Volatile.Read(ref disposed) != 0) return;
        var dispatcher = getDispatcher();
        if (dispatcher is null)
        {
            diagnostic("preview pump skipped: no UI dispatcher");
            return;
        }

        if (dispatcher.HasShutdownStarted) return;
        if (!dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(Start, DispatcherPriority.Normal);
            return;
        }

        Interlocked.Exchange(ref flushScheduled, 0);
        var current = timer ??= CreateTimer();
        if (Volatile.Read(ref disposed) != 0)
        {
            current.Stop();
            return;
        }
        if (!current.IsEnabled) current.Start();

        Interlocked.Exchange(ref running, 1);
        diagnostic("preview pump ready");
    }

    internal void Stop()
    {
        if (Volatile.Read(ref disposed) != 0) return;
        var dispatcher = getDispatcher();
        if (dispatcher?.HasShutdownStarted == true) return;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(Stop, DispatcherPriority.Normal);
            return;
        }

        if (hasActiveSets())
        {
            return;
        }

        StopAndFlush();
    }

    internal void RequestFlush()
    {
        if (Volatile.Read(ref disposed) != 0) return;
        var dispatcher = getDispatcher();
        if (dispatcher is null || dispatcher.HasShutdownStarted)
        {
            return;
        }

        var alreadyPending = Interlocked.Exchange(ref flushScheduled, 1) != 0;
        if (Volatile.Read(ref running) == 0 && !alreadyPending)
        {
            dispatcher.BeginInvoke(() =>
            {
                if (Volatile.Read(ref disposed) == 0 && Interlocked.Exchange(ref flushScheduled, 0) != 0)
                {
                    flush();
                }
            }, DispatcherPriority.Render);
        }
    }

    // Called from the UI tick. Do not post a tight loop when the pump is stopped.
    internal void RetryOnNextTick()
    {
        if (Volatile.Read(ref running) != 0)
            Interlocked.Exchange(ref flushScheduled, 1);
    }

    public void Dispose()
    {
        // Shutdown may be awaited by the dispatcher itself. Retire all callbacks
        // immediately, then stop the timer on its owner without waiting for that UI.
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        Interlocked.Exchange(ref running, 0);
        Interlocked.Exchange(ref flushScheduled, 0);
        var current = Interlocked.Exchange(ref timer, null);
        if (current is null) return;
        var dispatcher = current.Dispatcher;
        if (dispatcher.CheckAccess()) current.Stop();
        else if (!dispatcher.HasShutdownStarted)
            dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(current.Stop));
    }

    private DispatcherTimer CreateTimer()
    {
        var created = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = interval
        };
        created.Tick += (_, _) =>
        {
            if (Volatile.Read(ref disposed) == 0 && Interlocked.Exchange(ref flushScheduled, 0) != 0)
            {
                flush();
            }
        };
        return created;
    }

    private void StopAndFlush()
    {
        timer?.Stop();
        Interlocked.Exchange(ref running, 0);
        if (Interlocked.Exchange(ref flushScheduled, 0) != 0 && Volatile.Read(ref disposed) == 0)
        {
            flush();
            diagnostic("preview pump stopped with pending flush");
            return;
        }

        diagnostic("preview pump stopped");
    }
}

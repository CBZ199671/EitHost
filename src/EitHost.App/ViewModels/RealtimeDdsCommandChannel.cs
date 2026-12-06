using EitHost.Core.Hardware.Dds;

namespace EitHost.App.ViewModels;

// The realtime loop owns the port; manual excitation switches borrow that same client.
internal sealed class RealtimeDdsCommandChannel(DdsProtocolClient client)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private int closing;

    internal async Task<T> RunAsync<T>(Func<DdsProtocolClient, Task<T>> command, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref closing) != 0)
                throw new InvalidOperationException("实时采集正在停止，不能再切换激励。");
            return await command(client).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    internal async Task CloseAsync(Func<DdsProtocolClient, Task> stop, Action release)
    {
        if (Interlocked.Exchange(ref closing, 1) != 0) return;
        await gate.WaitAsync().ConfigureAwait(false);
        try { await stop(client).ConfigureAwait(false); }
        finally
        {
            try { release(); }
            finally { gate.Release(); }
        }
    }
}

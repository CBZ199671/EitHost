using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace EitHost.Core.Reconstruction.Neural;

/// <summary>Owns one serialized neural worker; training uses a separate instance.</summary>
public sealed class NeuralWorkerClient(NeuralRuntimeSettings settings) : IDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly object processGate = new();
    private Process? process;
    private Task? errorDrain;
    private readonly StringBuilder errors = new();
    private bool disposed;

    public async Task<JsonElement> CallAsync(object request, CancellationToken cancellationToken = default,
        IProgress<string>? progress = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var worker = EnsureStarted();
            await worker.StandardInput.WriteLineAsync(
                JsonSerializer.Serialize(request, NeuralJson.Options).AsMemory(), cancellationToken).ConfigureAwait(false);
            await worker.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
            while (true)
            {
                var line = await worker.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    if (errorDrain is not null)
                    {
                        try { await errorDrain.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false); }
                        catch (TimeoutException) { }
                    }
                    throw new IOException("神经网络后端已退出。" + ReadErrors());
                }
                if (!line.StartsWith("{\"eithost_neural\":", StringComparison.Ordinal)) continue;
                using var document = JsonDocument.Parse(line);
                var result = document.RootElement;
                if (result.TryGetProperty("progress", out var update))
                {
                    progress?.Report(update.GetString() ?? "");
                    continue;
                }
                if (result.TryGetProperty("error", out var error))
                    throw new InvalidOperationException(error.GetString());
                return result.Clone();
            }
        }
        catch
        {
            StopWorker();
            throw;
        }
        finally { gate.Release(); }
    }

    private Process EnsureStarted()
    {
        lock (processGate) return EnsureStartedCore();
    }

    private Process EnsureStartedCore()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (process is { HasExited: false }) return process;
        StopWorker();
        if (string.IsNullOrWhiteSpace(settings.Repository) || !settings.Repository.StartsWith('/'))
            throw new InvalidOperationException("请设置神经网络项目的 WSL 绝对路径。");
        var start = new ProcessStartInfo("wsl.exe")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in new[] { "-d", settings.Distro, "-e", "bash", "-lc",
            "cd " + ShellQuote(settings.Repository) + " && exec bash ./run.sh python -u -m wccn_eit.eithost_worker" })
            start.ArgumentList.Add(argument);
        process = Process.Start(start) ?? throw new IOException("无法启动神经网络后端。");
        lock (errors) errors.Clear();
        var reader = process.StandardError;
        errorDrain = Task.Run(async () =>
        {
            try
            {
                while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                    lock (errors)
                    {
                        errors.AppendLine(line);
                        if (errors.Length > 16000) errors.Remove(0, errors.Length - 16000);
                    }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        });
        return process;
    }

    private static string ShellQuote(string value) => "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";
    private string ReadErrors() { lock (errors) return errors.ToString(); }

    private void StopWorker()
    {
        lock (processGate) StopWorkerCore();
    }

    private void StopWorkerCore()
    {
        var worker = Interlocked.Exchange(ref process, null);
        if (worker is null) return;
        try { if (!worker.HasExited) worker.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        finally { worker.Dispose(); }
    }

    public void Dispose() { lock (processGate) { disposed = true; StopWorkerCore(); } }
}

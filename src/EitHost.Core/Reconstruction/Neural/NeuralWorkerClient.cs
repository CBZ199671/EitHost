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
                    throw new IOException(DescribeExit(settings, ReadErrors()));
                }
                if (!line.StartsWith("{\"eithost_neural\":", StringComparison.Ordinal))
                {
                    // WSL can write startup failures (including missing distributions) to stdout.
                    AppendDiagnostic(line);
                    continue;
                }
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
        if (string.IsNullOrWhiteSpace(settings.Distro))
            throw new InvalidOperationException("请在后端连接设置中填写已安装的 WSL 发行版。");
        if (string.IsNullOrWhiteSpace(settings.Repository) || !settings.Repository.StartsWith('/'))
            throw new InvalidOperationException("请设置神经网络项目的 WSL 绝对路径。");
        var start = new ProcessStartInfo("wsl.exe")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        start.Environment["WSL_UTF8"] = "1";
        foreach (var argument in new[] { "-d", settings.Distro, "-e", "bash", "-lc",
            "cd -- " + ShellQuote(settings.Repository) + " || { echo EITHOST_NEURAL_NO_DIRECTORY >&2; exit 1; }; " +
            "test -r ./run.sh || { echo EITHOST_NEURAL_NO_LAUNCHER >&2; exit 1; }; " +
            "exec bash ./run.sh python -u -m wccn_eit.eithost_worker" })
            start.ArgumentList.Add(argument);
        process = Process.Start(start) ?? throw new IOException("无法启动神经网络后端。");
        lock (errors) errors.Clear();
        var reader = process.StandardError;
        errorDrain = Task.Run(async () =>
        {
            try
            {
                while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                    AppendDiagnostic(line);
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        });
        return process;
    }

    private static string ShellQuote(string value) => "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";
    private void AppendDiagnostic(string line)
    {
        lock (errors)
        {
            errors.AppendLine(line);
            if (errors.Length > 16000) errors.Remove(0, errors.Length - 16000);
        }
    }

    internal static string DescribeExit(NeuralRuntimeSettings settings, string detail)
    {
        detail = detail.Replace("\0", "").Trim();
        var reason = detail switch
        {
            _ when detail.Contains("WSL_E_DISTRO_NOT_FOUND", StringComparison.OrdinalIgnoreCase)
                => "找不到指定的 WSL 发行版，请在后端连接设置中填写本机已安装的发行版。",
            _ when detail.Contains("EITHOST_NEURAL_NO_DIRECTORY")
                => "无法进入神经网络项目目录，请检查后端连接设置中的路径。",
            _ when detail.Contains("EITHOST_NEURAL_NO_LAUNCHER")
                => "神经网络项目缺少可读的 run.sh，请检查安装目录和文件权限。",
            _ when detail.Contains("complex64-cuda") || detail.Contains("CUDA")
                => "神经网络 CUDA 环境不可用，请检查 PyEIDORS 的 complex64-cuda 运行环境和显卡。",
            _ => "神经网络后端已退出，请检查后端连接设置和运行环境。"
        };
        detail = detail.Replace("EITHOST_NEURAL_NO_DIRECTORY", "").Replace("EITHOST_NEURAL_NO_LAUNCHER", "").Trim();
        return $"{reason}\nWSL · {settings.Distro} · {settings.Repository}\n{detail}".TrimEnd();
    }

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

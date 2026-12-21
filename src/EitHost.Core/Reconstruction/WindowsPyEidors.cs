using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using EitHost.Core.Storage.Hdf5;

namespace EitHost.Core.Reconstruction;

/// <summary>Windows package entry points. Never pass a manifest shell command to cmd.exe.</summary>
public static class WindowsPyEidors
{
    public const string RuntimeId = "pyeidors-1.5-win64";
    public const string WorkerRuntimeId = "pyeidors-worker-v1";
    public const string CpuProfile = "cpu-paper";
    public const string DockerProfile = "docker-pyeidors-1.5";

    public static bool IsDrivePath(string path) =>
        OperatingSystem.IsWindows() && Path.IsPathFullyQualified(path) &&
        path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':';

    public static bool HasRuntime(string path) => HasEmbeddedPython(path) ||
        (IsDrivePath(path) && File.Exists(Worker(path)));

    internal static bool IsValidWorkerProfile(string profile) =>
        profile.Length is > 0 and <= 80 && char.IsAsciiLetterOrDigit(profile[0]) &&
        profile.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static bool HasEmbeddedPython(string path) =>
        IsDrivePath(path) && File.Exists(Interpreter(path)) &&
        File.Exists(Path.Combine(path, "runtime", "win64", "python311._pth"));

    private static string Worker(string path) =>
        Path.Combine(path, "runtime", "win64", "pyeidors-worker.exe");

    private static string Interpreter(string path) =>
        Path.Combine(path, "runtime", "win64", "python.exe");

    internal static ProcessStartInfo StartInfo(
        WslPyEidorsReconstructionOptions options, string command, int? threads = null,
        string? inputPath = null, string? outputPath = null)
    {
        var root = options.ResolveBackendRepositoryPath();
        if (command is not ("serve" or "doctor" or "reconstruct"))
            throw new ArgumentOutOfRangeException(nameof(command));
        var native = options.WindowsRuntime == WorkerRuntimeId;
        if (!options.UsesWindowsRuntime || !IsDrivePath(root) ||
            (native ? !File.Exists(Worker(root)) : !HasEmbeddedPython(root)))
            throw new InvalidOperationException("PyEIDORS 运行时缺失。请完整解压 Windows 包，选择包含 pyeidors.backend.json 的目录。");
        var profile = options.BackendProfile;
        var info = new ProcessStartInfo
        {
            FileName = native ? Worker(root) : Interpreter(root),
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = command == "serve",
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (native)
        {
            if (!IsValidWorkerProfile(profile))
                throw new InvalidOperationException("PyEIDORS worker profile 无效。");
            info.ArgumentList.Add(command);
        }
        else
        {
            var docker = profile switch
            {
                DockerProfile or "docker-real" or "docker-complex64" or "docker-complex128" => true,
                CpuProfile or "cpu-real" or "cpu-complex64" or "cpu-complex128" => false,
                _ => throw new InvalidOperationException($"Unsupported PyEIDORS 1.5 Windows profile '{profile}'.")
            };
            foreach (var arg in new[] { "-I", "-B", "-X", "utf8", "-u", "-m",
                         docker ? "pyeidors.eithost.docker" : "pyeidors.eithost",
                         "--mesh", profile is CpuProfile or DockerProfile ? "eithost" : "v1", command })
                info.ArgumentList.Add(arg);
        }
        if (native || command == "doctor")
        {
            info.ArgumentList.Add("--profile");
            info.ArgumentList.Add(profile);
        }
        if (command == "reconstruct")
        {
            info.ArgumentList.Add("--input");
            info.ArgumentList.Add(Path.GetFullPath(inputPath!));
            info.ArgumentList.Add("--output");
            info.ArgumentList.Add(Path.GetFullPath(outputPath!));
        }

        info.Environment["EIT_APP_BACKEND_WORKER_HDF5_COMPRESSION"] = "off";
        info.Environment["EIT_APP_BACKEND_WORKER_HDF5_SHUFFLE"] = "off";
        foreach (var key in new[] { "OPENBLAS_NUM_THREADS", "OMP_NUM_THREADS", "MKL_NUM_THREADS", "NUMEXPR_NUM_THREADS" })
            info.Environment[key] = (threads ?? 1).ToString(CultureInfo.InvariantCulture);
        return info;
    }

    /// <summary>Runs only for an explicit selection, before saving or replacing a working backend.</summary>
    public static async Task VerifyAsync(WslPyEidorsReconstructionOptions options, CancellationToken cancellationToken)
    {
        var info = StartInfo(options, "doctor");
        using var process = Hdf5ChildProcess.Start(info)
            ?? throw new InvalidOperationException("无法启动 PyEIDORS 后端自检。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("PyEIDORS 自检超时。请确认运行环境可用后重试。");
        }

        if (process.ExitCode != 0)
        {
            var error = (await stderr.ConfigureAwait(false)).Trim();
            var detail = error.Length > 750 ? error[..750] : error;
            var hint = options.WindowsRuntime == WorkerRuntimeId
                ? "PyEIDORS worker 自检失败，请检查所选运行环境与设备。"
                : options.BackendProfile.StartsWith("docker-", StringComparison.Ordinal)
                ? "请确认 Docker Desktop 已启动，使用 Linux 容器和含镜像的 Windows 包，或选择 PyEIDORS 1.5 · Windows CPU。"
                : "请完整解压 PyEIDORS 1.5 Windows 包。";
            throw new InvalidOperationException($"{hint} {detail}");
        }

        using var report = JsonDocument.Parse(await stdout.ConfigureAwait(false));
        ValidateDoctor(options, report.RootElement);
    }

    internal static void ValidateDoctor(WslPyEidorsReconstructionOptions options, JsonElement result)
    {
        bool Matches(string name, string value) => result.TryGetProperty(name, out var field) &&
            field.ValueKind == JsonValueKind.String && field.GetString() == value;
        bool Number(string name, int expected) => result.TryGetProperty(name, out var field) &&
            field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out var n) && n == expected;
        bool Includes(string name, string value) => result.TryGetProperty(name, out var field) &&
            field.ValueKind == JsonValueKind.Array && field.EnumerateArray().Any(item =>
                item.ValueKind == JsonValueKind.String && item.GetString() == value);

        if (result.ValueKind != JsonValueKind.Object || !Matches("status", "ok") ||
            !Matches("profile", options.BackendProfile) ||
            !result.TryGetProperty("zero_control", out var zero) || zero.ValueKind != JsonValueKind.True)
            throw new InvalidOperationException("PyEIDORS 自检失败，请检查所选目录、路线和零输入结果。");

        if (options.WindowsRuntime == WorkerRuntimeId)
        {
            if (!Number("eitHostProtocol", WslPyEidorsBackendManifest.ProtocolMajor) ||
                !Includes("transports", "memory_hdf5_v1") ||
                !Includes("commands", "reconstruct") || !Includes("commands", "reconstruct_sequence") ||
                !Includes("commands", "pseudo3d_kriging"))
                throw new InvalidOperationException("PyEIDORS worker 协议或成像能力不匹配，需要二维、时序和伪三维接口。");
            if (options.BackendRequiresGpu && !Matches("device", "gpu"))
                throw new InvalidOperationException("所选路线需要 GPU，后端未确认 GPU 就绪。");
        }
        else if (options.BackendProfile is CpuProfile or DockerProfile &&
                 (!Number("cells", 2650) || !Number("nodes", 1398)))
            throw new InvalidOperationException("PyEIDORS 1.5 网格不匹配，需要 2650 个单元、1398 个节点。");
    }
}

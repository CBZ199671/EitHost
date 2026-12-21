using System.Text.Json;
using EitHost.App.ViewModels;
using EitHost.App.ViewModels.Workspaces;
using EitHost.Core.Reconstruction;

namespace EitHost.Tests.App;

public sealed class PyEidorsPortableTests
{
    [Fact]
    public void InstalledBackendIsSuggestedOnlyWhenCompleteAndDoesNotReplaceASelection()
    {
        var home = Directory.CreateTempSubdirectory("EitHost 中文 (CPU) ");
        try
        {
            string? Suggest(string? previous = null, bool portable = true) =>
                ApplicationCoordinatorViewModel.BackendPickerStartDirectory(home.FullName, previous, portable);
            Assert.Null(Suggest());
            var root = Path.Combine(home.FullName, "Programs", "PyEIDORS-1.5");
            var runtime = Directory.CreateDirectory(Path.Combine(root, "runtime", "win64"));
            File.WriteAllText(Path.Combine(root, WslPyEidorsBackendManifest.FileName), "{}");
            Assert.Null(Suggest());
            File.WriteAllText(Path.Combine(runtime.FullName, "python.exe"), "not executed");
            File.WriteAllText(Path.Combine(runtime.FullName, "python311._pth"), "not executed");
            Assert.Equal(root, Suggest());
            Assert.Equal(root, Suggest("", false));
            Assert.Null(Suggest("/opt/eit", false));
            var existing = Directory.CreateDirectory(Path.Combine(home.FullName, "Existing", "runtime", "win64"));
            File.WriteAllText(Path.Combine(existing.FullName, "pyeidors-worker.exe"), "not executed");
            Assert.Equal(Path.Combine(home.FullName, "Existing"), Suggest(Path.Combine(home.FullName, "Existing")));
        }
        finally
        {
            home.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("\"eitHostProtocol\": 1,")]
    public void LegacyAndAdditiveManifestsKeepExistingCommands(string version)
    {
        var directory = Directory.CreateTempSubdirectory("EitHost-legacy-");
        var path = Path.Combine(directory.FullName, WslPyEidorsBackendManifest.FileName);
        try
        {
            File.WriteAllText(path, $$$"""
                { {{{version}}} "defaultProfile":"existing", "extra":{"unit":"V"},
                  "profiles":{"existing":{"workerLaunchCommand":"bash worker.sh serve","newOption":true}} }
                """);
            var snapshot = WslPyEidorsBackendManifest.LoadSnapshotOrThrow("", directory.FullName);
            var legacy = Assert.Single(snapshot.Profiles);
            Assert.Equal("bash worker.sh serve", legacy.WorkerLaunchCommand);
            Assert.False(legacy.SupportsWindowsPortable);
            Assert.True(WslPyEidorsBackendManifest.TryLoadProfile("", directory.FullName, null, out _));
        }
        finally
        {
            File.Delete(path);
            directory.Delete();
        }
    }

    [Fact]
    public async Task UnknownMajorIsRejectedBeforeLaunchingOrSaving()
    {
        var directory = Directory.CreateTempSubdirectory("EitHost-unsupported-");
        var path = Path.Combine(directory.FullName, WslPyEidorsBackendManifest.FileName);
        var runtime = Directory.CreateDirectory(Path.Combine(directory.FullName, "runtime", "win64"));
        var worker = Path.Combine(runtime.FullName, "pyeidors-worker.exe");
        try
        {
            File.WriteAllText(path, """
                {"eitHostProtocol":9,"defaultProfile":"next","profiles":{
                  "next":{"windowsRuntime":"pyeidors-worker-v1","workerLaunchCommand":"unused"}}}
                """);
            File.WriteAllText(worker, "must never execute");
            var saved = 0;
            using var picker = new RealtimeBackendController(directory.FullName,
                initialOptions: new WslPyEidorsReconstructionOptions(DistroName: ""),
                saveUserConfig: _ => { saved++; return "unexpected"; });
            var before = picker.Options;
            var failure = await Assert.ThrowsAsync<PyEidorsReconstructionException>(
                () => picker.SelectRepositoryPathAsync(directory.FullName));
            Assert.Contains("eitHostProtocol", failure.Message);
            Assert.Same(before, picker.Options);
            Assert.Equal(0, saved);
            Assert.False(WslPyEidorsBackendManifest.TryLoadProfiles("", directory.FullName, out _));
            Assert.False(WslPyEidorsBackendManifest.TryLoadProfile("", directory.FullName, "next", out _));
        }
        finally
        {
            File.Delete(worker);
            runtime.Delete();
            runtime.Parent!.Delete();
            File.Delete(path);
            directory.Delete();
        }
    }

    [Fact]
    public void NewNativeProfileUsesFixedWorkerAndRequiresAllImagingOperations()
    {
        var directory = Directory.CreateTempSubdirectory("EitHost worker ");
        var path = Path.Combine(directory.FullName, WslPyEidorsBackendManifest.FileName);
        var runtime = Directory.CreateDirectory(Path.Combine(directory.FullName, "runtime", "win64"));
        var worker = Path.Combine(runtime.FullName, "pyeidors-worker.exe");
        try
        {
            File.WriteAllText(worker, "declaration only");
            File.WriteAllText(path, """
                {"eitHostProtocol":1,"defaultProfile":"next-gpu","profiles":{
                  "next-gpu":{"windowsRuntime":"pyeidors-worker-v1","requiresGpu":true,"additional":1}}}
                """);
            var snapshot = WslPyEidorsBackendManifest.LoadSnapshotOrThrow("", directory.FullName);
            var options = WslPyEidorsBackendManifest.ResolveConfiguredOrDefault(
                new WslPyEidorsReconstructionOptions("", directory.FullName), snapshot);
            Assert.True(options.UsesWindowsRuntime);
            var start = WindowsPyEidors.StartInfo(options, "serve");
            Assert.False(start.UseShellExecute);
            Assert.Equal(worker, start.FileName);
            Assert.Equal(new[] { "serve", "--profile", "next-gpu" }, start.ArgumentList);
            var run = WindowsPyEidors.StartInfo(options, "reconstruct", inputPath: path, outputPath: path + ".h5");
            Assert.Equal(new[] { "reconstruct", "--profile", "next-gpu", "--input", path, "--output", path + ".h5" }, run.ArgumentList);
            const string response = """
                {"status":"ok","profile":"next-gpu","zero_control":true,"device":"gpu","eitHostProtocol":1,
                 "transports":["memory_hdf5_v1"],"commands":["reconstruct","reconstruct_sequence","pseudo3d_kriging","extra"]}
                """;
            WindowsPyEidors.ValidateDoctor(options, JsonSerializer.Deserialize<JsonElement>(response));
            foreach (var bad in new[] { response.Replace("pseudo3d_kriging", "other"),
                         response.Replace("\"gpu\"", "\"cpu\""), response.Replace(":1,", ":2,") })
                Assert.Throws<InvalidOperationException>(() =>
                    WindowsPyEidors.ValidateDoctor(options, JsonSerializer.Deserialize<JsonElement>(bad)));
            Assert.Throws<InvalidOperationException>(() => WindowsPyEidors.StartInfo(
                options with { BackendProfile = "--invalid" }, "serve"));
        }
        finally
        {
            File.Delete(worker);
            runtime.Delete();
            runtime.Parent!.Delete();
            File.Delete(path);
            directory.Delete();
        }
    }

    [Fact]
    public async Task EmptyInstallationOffersBothProfilesAndProtectsConfigurationOnFailure()
    {
        var saved = 0;
        using var chooser = new RealtimeBackendController(
            Path.GetTempPath(),
            initialOptions: new WslPyEidorsReconstructionOptions(DistroName: ""),
            saveUserConfig: _ => { saved++; return "unexpected"; });
        var cpu = chooser.PickerOptions.Single(p => p.Label == "PyEIDORS 1.5 · Windows CPU");
        Assert.Equal("cpu-paper", chooser.PortableSelection(cpu.Value));
        var docker = chooser.PickerOptions.Single(p => p.Value == "docker-pyeidors-1.5");
        Assert.Equal("docker-pyeidors-1.5", chooser.PortableSelection(docker.Value));
        await Assert.ThrowsAsync<InvalidOperationException>(() => chooser.SelectRepositoryPathAsync(
            Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), windowsProfile: "cpu-paper"));
        Assert.Empty(chooser.Options.BackendProfile);
        Assert.Equal(0, saved);
    }

    [Fact]
    public void PortableManifestNeverChangesTheWslLaunchMode()
    {
        var profile = new WslPyEidorsBackendProfile(
            "docker-pyeidors-1.5", "docker-pyeidors-1.5", "", "", "bash scripts/eithost-docker.sh serve",
            null, false, false) { SupportsWindowsPortable = true };
        var snapshot = new WslPyEidorsBackendManifestSnapshot(profile.ProfileName, [profile]);
        var options = WslPyEidorsBackendManifest.ResolveConfiguredOrDefault(
            new WslPyEidorsReconstructionOptions("Ubuntu", "/home/test/PyEIDORS"), snapshot);
        Assert.False(options.UsesWindowsRuntime);
        Assert.Equal(profile.WorkerLaunchCommand, options.WorkerLaunchCommand);
    }

    [CpuPackageFact]
    public async Task CpuInstallerWorksFromANewPathWithoutWslOrDocker()
    {
        var package = Environment.GetEnvironmentVariable("EITHOST_TEST_CPU_ROOT")!;
        var home = Directory.CreateTempSubdirectory("EitHost 便携 (CPU) ");
        try
        {
            using var picker = new RealtimeBackendController(home.FullName,
                initialOptions: new WslPyEidorsReconstructionOptions(DistroName: ""),
                saveUserConfig: value => WslPyEidorsReconstructionOptionsLoader.SaveUserConfig(value, home.FullName));
            await picker.SelectRepositoryPathAsync(package, windowsProfile: WindowsPyEidors.CpuProfile);
            var saved = WslPyEidorsReconstructionOptionsLoader.Load(
                baseDirectory: home.FullName, localAppDataDirectory: home.FullName, getEnvironmentVariable: _ => null);
            Assert.Equal(package, saved.BackendRepositoryPath);
            Assert.Equal(WindowsPyEidors.CpuProfile, saved.BackendProfile);
            // Launch state is derived from the installed manifest on each application start.
            Assert.False(saved.UsesWindowsRuntime);
            using var restarted = new RealtimeBackendController(home.FullName, initialOptions: saved,
                saveUserConfig: _ => throw new InvalidOperationException("Startup must not change saved settings."));
            Assert.True(restarted.Options.UsesWindowsRuntime);
            Assert.Equal(package, restarted.Options.ResolveBackendRepositoryPath());
            Assert.Equal(WindowsPyEidors.CpuProfile, restarted.GetValidatedStartProfile());
            Assert.Equal(WindowsPyEidors.CpuProfile, picker.GetValidatedStartProfile());
        }
        finally
        {
            home.Delete(recursive: true);
        }
    }

    private sealed class CpuPackageFactAttribute : FactAttribute
    {
        public CpuPackageFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("EITHOST_TEST_CPU_ROOT")))
                Skip = "Set EITHOST_TEST_CPU_ROOT to a Windows CPU installation.";
        }
    }

    [PortablePackageFact]
    public async Task SelectPersistRestartAndSwitchWithoutAWindowsDistro()
    {
        var package = Environment.GetEnvironmentVariable("EITHOST_TEST_PYEIDORS15_ROOT")!;
        var directory = Directory.CreateTempSubdirectory("EitHost-1.5-selection-");
        var saved = Path.Combine(directory.FullName, "EitHost", "eithost.reconstruction.json");
        try
        {
            string Save(WslPyEidorsReconstructionOptions value) =>
                WslPyEidorsReconstructionOptionsLoader.SaveUserConfig(value, directory.FullName);
            using (var picker = new RealtimeBackendController(directory.FullName,
                       initialOptions: new WslPyEidorsReconstructionOptions(DistroName: ""), saveUserConfig: Save))
            {
                var cpu = picker.PortableSelection(RealtimeBackendController.WindowsCpuPicker);
                await picker.SelectRepositoryPathAsync(package, windowsProfile: cpu);
                Assert.Equal("cpu-paper", picker.GetValidatedStartProfile());
                Assert.True(picker.Options.UsesWindowsRuntime);
                Assert.Equal(package, picker.DisplayPath);
            }
            var persisted = WslPyEidorsReconstructionOptionsLoader.Load(
                baseDirectory: directory.FullName, localAppDataDirectory: directory.FullName, getEnvironmentVariable: _ => null);
            using var restored = new RealtimeBackendController(directory.FullName, initialOptions: persisted, saveUserConfig: Save);
            Assert.True(restored.Options.UsesWindowsRuntime);
            Assert.Equal("cpu-paper", restored.GetValidatedStartProfile());
            Assert.Single(restored.PickerOptions, p => p.Value == WindowsPyEidors.DockerProfile);
            Assert.Null(restored.PortableSelection(WindowsPyEidors.DockerProfile));
            await restored.SelectProfileAsync(WindowsPyEidors.DockerProfile);
            Assert.Equal("docker-pyeidors-1.5", restored.GetValidatedStartProfile());
            Assert.True(restored.Options.UsesWindowsRuntime);
            var launch = WindowsPyEidors.StartInfo(restored.Options, "serve");
            Assert.Equal(Path.Combine(package, "runtime", "win64", "python.exe"), launch.FileName);
            Assert.Contains("pyeidors.eithost.docker", launch.ArgumentList);
            Assert.Equal(WindowsPyEidors.DockerProfile, WslPyEidorsReconstructionOptionsLoader.Load(
                baseDirectory: directory.FullName, localAppDataDirectory: directory.FullName,
                getEnvironmentVariable: _ => null).BackendProfile);
        }
        finally
        {
            if (File.Exists(saved))
                File.Delete(saved);
            if (Directory.Exists(Path.GetDirectoryName(saved)!))
                Directory.Delete(Path.GetDirectoryName(saved)!);
            directory.Delete();
        }
    }

    private sealed class PortablePackageFactAttribute : FactAttribute
    {
        public PortablePackageFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("EITHOST_TEST_PYEIDORS15_ROOT")))
                Skip = "Set EITHOST_TEST_PYEIDORS15_ROOT to an extracted Windows package with the offline Docker image.";
        }
    }
}

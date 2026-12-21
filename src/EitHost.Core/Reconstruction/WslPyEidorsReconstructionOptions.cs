namespace EitHost.Core.Reconstruction;

public sealed record WslPyEidorsReconstructionOptions(
    string DistroName = "Ubuntu-22.04",
    string BackendRepositoryPath = "",
    string? ExchangeDirectory = null,
    string BackendProfile = "",
    bool UseNixDevelop = false,
    string NixDevelopProfile = "",
    string WorkerExecutable = "eit-backend-worker",
    string WorkerArguments = "serve",
    string? WorkerLaunchCommand = null,
    string? DoctorCommand = null)
{
    internal bool BackendRequiresGpu { get; init; }

    internal bool BackendRequiresAmgx { get; init; }

    internal bool BackendRequiresCanonicalMeshIndex { get; init; }

    public string? ComplexPrecision { get; internal init; }

    // Derived from the selected manifest each time, never trusted from a saved launch command.
    public bool UsesWindowsRuntime { get; internal init; }
    public string? WindowsRuntime { get; internal init; }

    internal string WorkerPath(string path) =>
        UsesWindowsRuntime ? Path.GetFullPath(path) : WslPathMapper.ToWslPath(path);

    public string ResolveExchangeDirectory()
    {
        return string.IsNullOrWhiteSpace(ExchangeDirectory)
            ? Path.Combine(AppContext.BaseDirectory, "Data", ".exchange", "pyeidors")
            : Path.GetFullPath(ExchangeDirectory);
    }

    public string ResolveBackendRepositoryPath()
    {
        if (string.IsNullOrWhiteSpace(BackendRepositoryPath))
        {
            throw new InvalidOperationException("PyEIDORS backend repository path is empty.");
        }

        var trimmed = BackendRepositoryPath.Trim();
        if (UsesWindowsRuntime)
            return Path.GetFullPath(trimmed);
        return Path.IsPathFullyQualified(trimmed)
            ? WslPathMapper.ToWslPath(trimmed)
            : trimmed.Replace('\\', '/');
    }
}

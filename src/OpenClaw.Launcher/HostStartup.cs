namespace OpenClaw.Launcher;

// The collaborators the host startup path needs, so that startup itself can be
// exercised outside the production process. Main supplies the real ones; the
// NativeAOT scenario driver and the xUnit suite supply fixture-owned storage
// and dependencies that cannot reach the user's profile or start a real child
// process.
internal sealed class HostStartup
{
    public required HostEntrypoint Entrypoint { get; init; }

    public required Func<HostDiagnosticLog> CreateDiagnostics { get; init; }

    public required string BaseDirectory { get; init; }

    public required TextWriter Output { get; init; }

    public required TextWriter Error { get; init; }

    public bool UsesProcessConsoleWriters { get; init; }

    public Session.IInstallationLifecycle? InstallationLifecycle { get; init; }
    public string? ArchiveDirectory { get; init; }

    public Func<string, string?>? ReadEnvironmentVariable { get; init; }

    public Func<CancellationToken, Task<Mxc.MxcReadinessReport>>? ProbeReadiness { get; init; }

    public Func<string?>? GetPackageFamilyName { get; init; }

    public Func<bool>? IsInteractive { get; init; }

    public Func<HostOptions, HostEnvironment>? ReadEnvironment { get; init; }

    public static HostStartup CreateProduction() => new()
    {
        Entrypoint = HostEntrypointResolver.Resolve(),
        CreateDiagnostics = HostDiagnosticLog.Create,
        BaseDirectory = AppContext.BaseDirectory,
        Output = Console.Out,
        Error = Console.Error,
        UsesProcessConsoleWriters = true,
        InstallationLifecycle = Session.InstallationLifecycle.Production,
        ArchiveDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            StateTransfer.StateArchiveStore.DirectoryName)
    };
}

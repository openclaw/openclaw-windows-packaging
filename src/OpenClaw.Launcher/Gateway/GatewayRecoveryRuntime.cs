using System.Text.Json;
using OpenClaw.Launcher.Session;

namespace OpenClaw.Launcher.Gateway;

internal sealed record GatewayPassiveStatus(
    int Version,
    string SessionState,
    string GatewayState,
    bool? ExpectedRunning,
    string Observation,
    string Reason,
    string? OperationId = null,
    GatewayRecoveryOperation? Operation = null,
    GatewayRecoveryTarget? Target = null);

internal sealed record PassiveStatusCommandResult(
    GatewayPassiveStatus Host,
    GatewayRecoveryCapability Capability) : IClawCtlResult
{
    public string Command => "status";
    public int ExitCode => Host.Reason is "setup-required" or "cannot-inspect" or "journal-unreadable" or "lifecycle-busy" ? 1 : 0;
}

internal static class GatewayRecoveryRuntime
{
    private static string DirectoryPath(SessionRuntime runtime) =>
        Path.Combine(runtime.Paths.StateRoot, "recovery-operations");

    private static NamedSessionLock JournalLock(SessionRuntime runtime) =>
        new NamedSessionLock(DirectoryPath(runtime));

    internal static GatewayRecoveryTarget? ReadTarget(SessionRuntime runtime, HostOptions options)
    {
        SetupStateResult setup = runtime.SetupState.Read(runtime.ApplicationId);
        SessionRecord? record = runtime.Coordinator.GetRecordedStatus().Record;
        if (setup.Record?.Phase != SetupPhase.Ready || record is null ||
            setup.Record.SandboxId != record.SandboxId || record.Generation is null ||
            options.PackagedApplicationDirectory is null)
        {
            return null;
        }
        return new(runtime.ApplicationId, record.SandboxId, record.Generation,
            ClawCtlBuildMetadata.PackageVersion, options.PackagedApplicationDirectory);
    }

    internal static GatewayRecoveryCoordinator Create(
        SessionRuntime runtime,
        HostOptions options,
        Action<string> log)
    {
        return new(
            new GatewayRecoveryOperationStore(DirectoryPath(runtime)),
            JournalLock(runtime),
            runtime.LifecycleLock,
            () => ReadTarget(runtime, options),
            () => GatewayRecoveryPayload.Read(options.PackagedApplicationDirectory),
            id =>
            {
                if (!PackageExecutionAlias.TryResolve(
                    AppContext.BaseDirectory, runtime.Paths.PackageFamilyName!, "Control", "openclaw.exe",
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    out string? alias, out string? error))
                {
                    throw new SessionException($"The package-qualified recovery worker is unavailable. {error}");
                }
                int pid = PayloadPrewarmNative.StartDetached(
                    alias, $"gateway-service repair run --operation-id {id} --json");
                log($"Recovery worker {pid} accepted operation {id}.");
            },
            async token =>
            {
                SessionRecord record = runtime.RequireSetup();
                record = await runtime.Coordinator.StartRecordedAsync(token).ConfigureAwait(false);
                await runtime.PrepareArtifactsUnderLockAsync(record, options, token).ConfigureAwait(false);
            },
            token =>
            {
                SessionRecord record = runtime.RequireSetup();
                string application = options.RequirePackagedApplicationDirectory();
                string? nativeRoot = runtime.GetAgentNativeRoot();
                return runtime.Executor.ExecuteCaptureAsync(
                    record,
                    new SessionExecutionRequest(
                        runtime.RequireStagedHelper(record),
                        runtime.RequireAgentNodePath(options.RequirePackagedNodeArchivePath()),
                        application,
                        ["doctor", "--repair", "--non-interactive", "--update-phase",
                            "--database-migrations-only", "--plan", "--json"],
                        record.WorkspacePath!)
                    {
                        NativeRootPath = nativeRoot,
                        NodeArgumentsPrefix = nativeRoot is null ? null :
                            OpenClawRuntimeEnvironment.BuildNativeRedirectNodeArguments(
                                Program.ResolveNativeRedirectPreloadPath()),
                        AdditionalEnvironment = nativeRoot is null ? null :
                            OpenClawRuntimeEnvironment.BuildNativeRedirect(application, nativeRoot)
                    },
                    token);
            },
            log);
    }

    public static PassiveStatusCommandResult ReadPassive(
        SessionRuntime runtime, HostOptions options, Action<string> log)
    {
        GatewayRecoveryCapability capability = GatewayRecoveryPayload.Read(options.PackagedApplicationDirectory);
        using ISessionLockHandle? snapshot = runtime.LifecycleLock.TryAcquire(TimeSpan.Zero);
        if (snapshot is null)
        {
            return new(new(1, "unknown", "unknown", null, "cannot-inspect", "lifecycle-busy"), capability);
        }
        using ISessionLockHandle? journal = JournalLock(runtime).TryAcquire(TimeSpan.Zero);
        if (journal is null)
        {
            return new(new(1, "unknown", "unknown", null, "cannot-inspect", "lifecycle-busy"), capability);
        }
        GatewayRecoveryTarget? target = ReadTarget(runtime, options);
        SetupStateResult setup = runtime.SetupState.Read(runtime.ApplicationId);
        SessionStatus session = runtime.Coordinator.GetRecordedStatus();
        GatewayStateResult gateway = runtime.GatewayState.Read();
        GatewayRecoveryOperation? operation;
        try
        {
            operation = new GatewayRecoveryOperationStore(DirectoryPath(runtime)).ReadAll()
                .Where(item => item.Target == target)
                .OrderByDescending(item => item.UpdatedUtc).FirstOrDefault();
        }
        catch (Exception exception) when (exception is SessionException or IOException or
            UnauthorizedAccessException or JsonException)
        {
            log($"Passive recovery journal inspection failed: {DiagnosticFailure.Describe(exception)}");
            return new(new(1, "unknown", "unknown", null, "cannot-inspect", "journal-unreadable"), capability);
        }
        bool ready = target is not null;
        bool? expected = ready && (gateway.Record is not null || gateway.Fault == GatewayStateFault.Missing)
            ? gateway.Record is not null && !gateway.Record.AutostartDisabled
            : null;
        string reason = !ready ? "setup-required" :
            gateway.Record is null && gateway.Fault != GatewayStateFault.Missing ? "cannot-inspect" :
            operation is { Terminal: false } ? "operation-pending" :
            operation?.Outcome == "blocked" ? operation.Reason ?? "recovery-blocked" :
            expected == false ? "start-disabled" : "not-observed";
        return new(new(
            1,
            ready ? "recorded" : session.Availability == SessionAvailability.None ? "not-configured" : "unknown",
            gateway.Record is null
                ? gateway.Fault == GatewayStateFault.Missing ? "not-recorded" : "unknown"
                : gateway.Record.LaunchPending ? "launch-recorded" : "last-observed",
            expected,
            "cannot-inspect",
            reason,
            operation?.Id,
            operation,
            target), capability);
    }
}

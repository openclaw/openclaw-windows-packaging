using OpenClaw.Launcher.Session;

namespace OpenClaw.Launcher.Gateway;

internal sealed record GatewayRecoveryTarget(
    string ApplicationId, string SandboxId, string Generation, string PackageVersion, string ApplicationDirectory);

internal sealed record GatewayPassiveStatus(
    int Version,
    string SessionState,
    string GatewayState,
    bool? ExpectedRunning,
    string Observation,
    string Reason,
    GatewayRecoveryTarget? Target = null);

internal sealed record PassiveStatusCommandResult(
    GatewayPassiveStatus Host,
    GatewayRecoveryCapability Capability) : IClawCtlResult
{
    public string Command => "status";
    public int ExitCode => Host.Reason is "setup-required" or "host-record-unreadable" or "target-changed" or "lifecycle-busy" ? 1 : 0;
}

internal static class GatewayPassiveInspection
{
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

    public static PassiveStatusCommandResult ReadPassive(
        SessionRuntime runtime, HostOptions options)
    {
        GatewayRecoveryCapability capability = GatewayRecoveryPayload.Read(options.PackagedApplicationDirectory);
        using ISessionLockHandle? snapshot = runtime.LifecycleLock.TryAcquire(TimeSpan.Zero);
        if (snapshot is null)
        {
            return new(new(1, "unknown", "unknown", null, "cannot-inspect", "lifecycle-busy"), capability);
        }
        GatewayRecoveryTarget? target = ReadTarget(runtime, options);
        SessionStatus session = runtime.Coordinator.GetRecordedStatus();
        GatewayStateResult gateway = runtime.GatewayState.Read();
        bool ready = target is not null;
        bool foreign = gateway.Record is not null && (target is null ||
            !string.Equals(gateway.Record.SandboxId, target.SandboxId, StringComparison.Ordinal));
        bool? expected = !foreign && gateway.Record is not null ? !gateway.Record.AutostartDisabled : null;
        string reason = !ready ? "setup-required" : foreign ? "target-changed" :
            gateway.Record is null && gateway.Fault != GatewayStateFault.Missing ? "host-record-unreadable" :
            "records-only";
        return new(new(
            1,
            ready ? "recorded" : session.Availability == SessionAvailability.None ? "not-configured" : "unknown",
            !ready || foreign ? "unknown" : gateway.Record is null
                ? gateway.Fault == GatewayStateFault.Missing ? "not-recorded" : "unknown"
                : gateway.Record.LaunchPending ? "launch-recorded" : "last-observed",
            expected,
            "cannot-inspect",
            reason,
            target), capability);
    }
}

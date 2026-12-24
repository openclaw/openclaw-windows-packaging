using System.Text.Json;
using OpenClaw.SessionProtocol;
using OpenClaw.Launcher.Gateway;
using OpenClaw.Launcher.Session;
using OpenClaw.Launcher.Tests.Session;

namespace OpenClaw.Launcher.Tests.Gateway;

public sealed class GatewayPassiveInspectionTests : IDisposable
{
    private readonly string _root = TestDirectory.Create();

    [Theory]
    [InlineData("""{}""", false)]
    [InlineData("""{"openclaw":{"doctorUpdatePhaseProtocol":0}}""", false)]
    [InlineData("""{"openclaw":{"doctorUpdatePhaseProtocol":1}}""", true)]
    [InlineData("""{"openclaw":{"doctorUpdatePhaseProtocol":2}}""", false)]
    [InlineData("""{"openclaw":{"doctorUpdatePhaseProtocol":"1"}}""", false)]
    [InlineData("""{"openclaw":null}""", false)]
    [InlineData("""{""", false)]
    public void CapabilityComesFromExactBundledMetadataOnly(string json, bool supported)
    {
        File.WriteAllText(Path.Combine(_root, "package.json"), json);
        GatewayRecoveryCapability capability = GatewayRecoveryPayload.Read(_root);
        Assert.Equal(supported, capability.DoctorUpdatePhaseProtocol == 1);
        Assert.False(capability.RepairOperations);
    }

    [Fact]
    public void PassiveStatusNeedsNoHelperBackendOrCredentialsAndDoesNotChangeFiles()
    {
        var backend = new FakeMxcSessionClient();
        SessionRuntime runtime = SessionRuntime.Create(
            HostPaths.ForRoot(Path.Combine(_root, "state"), "OpenClaw.Gateway_test"),
            () => throw new InvalidOperationException("backend must not load"),
            _root, _ => { }, backend);
        File.WriteAllText(Path.Combine(_root, "package.json"),
            """{"openclaw":{"doctorUpdatePhaseProtocol":1}}""");
        string[] before = Directory.GetFiles(_root, "*", SearchOption.AllDirectories);

        PassiveStatusCommandResult result = GatewayPassiveInspection.ReadPassive(
            runtime, new HostOptions(_root, null, []));
        using var output = new StringWriter();
        ClawCtlJson.WriteResult(output, result);
        using JsonDocument document = JsonDocument.Parse(output.ToString());

        Assert.Equal("cannot-inspect", document.RootElement.GetProperty("host").GetProperty("observation").GetString());
        Assert.Equal(1, document.RootElement.GetProperty("integration").GetProperty("gatewayRecovery")
            .GetProperty("doctorUpdatePhaseProtocol").GetInt32());
        Assert.Empty(backend.Calls);
        Assert.Equal(before, Directory.GetFiles(_root, "*", SearchOption.AllDirectories));
        Assert.False(Directory.Exists(runtime.Paths.StateRoot));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PassiveStatusIgnoresOldJournalsWithoutClaimingLiveness(bool foreignGateway)
    {
        var backend = new FakeMxcSessionClient();
        SessionRuntime runtime = SessionRuntime.Create(
            HostPaths.ForRoot(Path.Combine(_root, "state"), "OpenClaw.Gateway_test"),
            () => throw new InvalidOperationException("backend must not load"),
            _root, _ => { }, backend);
        SessionRecord record = await runtime.Coordinator.EnsureStartedAsync(CancellationToken.None);
        runtime.CompleteSetup(record, new SessionRuntimeInstallResult
        {
            ExecutablePath = @"C:\fixture\node.exe",
            Version = "24.20.0",
            ArchiveName = "node.zip"
        }, startupEnabled: false, _root);
        var options = new HostOptions(_root, null, []);
        GatewayRecoveryTarget target = GatewayPassiveInspection.ReadTarget(runtime, options)!;
        string journalDirectory = Path.Combine(runtime.Paths.StateRoot, "recovery-operations");
        Directory.CreateDirectory(journalDirectory);
        string journal = Path.Combine(journalDirectory, "old.json");
        File.WriteAllText(journal, "old journal, intentionally unreadable as JSON");
        if (foreignGateway)
        {
            runtime.GatewayState.Write(new GatewayRecord
            {
                SandboxId = "iso:other",
                ProcessId = 888,
                ProcessStartTimeUtc = DateTimeOffset.UtcNow,
                StartedUtc = DateTimeOffset.UtcNow
            });
        }
        backend.Calls.Clear();

        PassiveStatusCommandResult result = GatewayPassiveInspection.ReadPassive(runtime, options);

        Assert.Equal(target, result.Host.Target);
        Assert.Null(result.Host.ExpectedRunning);
        Assert.Equal(foreignGateway ? "unknown" : "not-recorded", result.Host.GatewayState);
        Assert.Equal(foreignGateway ? "target-changed" : "records-only", result.Host.Reason);
        Assert.Equal("cannot-inspect", result.Host.Observation);
        using var output = new StringWriter();
        ClawCtlJson.WriteResult(output, result);
        using JsonDocument json = JsonDocument.Parse(output.ToString());
        JsonElement host = json.RootElement.GetProperty("host");
        Assert.False(host.TryGetProperty("operation", out _));
        Assert.False(host.TryGetProperty("operationId", out _));
        Assert.False(json.RootElement.GetProperty("integration").GetProperty("gatewayRecovery")
            .GetProperty("repairOperations").GetBoolean());
        Assert.Equal("old journal, intentionally unreadable as JSON", File.ReadAllText(journal));
        Assert.Empty(backend.Calls);
    }

    [Fact]
    public void BusyPassiveSnapshotReportsBusyWithoutStartingTheBackend()
    {
        var backend = new FakeMxcSessionClient();
        SessionRuntime runtime = SessionRuntime.Create(
            HostPaths.ForRoot(Path.Combine(_root, "state"), "OpenClaw.Gateway_test"),
            () => throw new InvalidOperationException("backend must not load"),
            _root, _ => { }, backend, lifecycleLock: new NeverFreeLock());

        PassiveStatusCommandResult result = GatewayPassiveInspection.ReadPassive(
            runtime, new HostOptions(_root, null, []));

        Assert.Equal("lifecycle-busy", result.Host.Reason);
        Assert.Null(result.Host.Target);
        Assert.Empty(backend.Calls);
        Assert.False(Directory.Exists(runtime.Paths.StateRoot));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}

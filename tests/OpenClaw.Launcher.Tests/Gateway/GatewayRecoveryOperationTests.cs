using System.ComponentModel;
using System.Text.Json;
using OpenClaw.SessionProtocol;
using OpenClaw.Launcher.Gateway;
using OpenClaw.Launcher.Session;
using OpenClaw.Launcher.Tests.Session;

namespace OpenClaw.Launcher.Tests.Gateway;

public sealed class GatewayRecoveryOperationTests : IDisposable
{
    private const string Id = "1234567890abcdef1234567890abcdef";
    private const string OtherId = "2234567890abcdef1234567890abcdef";
    private readonly string _root = TestDirectory.Create();
    private GatewayRecoveryTarget? _target = new("PFN:fixture", "iso:fixture", "generation", "1.0", @"C:\package\app");
    private int _starts;
    private int _prepares;
    private int _plans;
    private bool _capability = true;
    private bool _loseAcknowledgement;
    private Exception? _workerFailure;
    private string _receipt = """{"schema":"openclaw.doctor.update-phase.v1","result":"blocked","reason":"mutation-surface-unsupported"}""";

    private GatewayRecoveryOperationStore Store => new(Path.Combine(_root, "operations"));

    private GatewayRecoveryCoordinator Create(ISessionLock? lifecycle = null, ISessionLock? journal = null) => new(
        Store, journal ?? new AlwaysFreeLock(), lifecycle ?? new AlwaysFreeLock(), () => _target,
        () => new(1, _capability ? 1 : null, _capability ? null : "payload-unsupported"),
        id =>
        {
            _starts++;
            Assert.NotNull(Store.Read(id));
            if (_workerFailure is not null)
            {
                throw _workerFailure;
            }
            if (_loseAcknowledgement)
            {
                throw new IOException("fixture lost acknowledgement");
            }
        },
        _ =>
        {
            _prepares++;
            return Task.CompletedTask;
        },
        _ =>
        {
            _plans++;
            return Task.FromResult(new SessionCommandCaptureResult(1, _receipt, "token=do-not-surface"));
        },
        _ => { });

    [Fact]
    public async Task AcceptanceIsDurableAndDuplicateOrConcurrentRequestsNeverReplayTheWorker()
    {
        GatewayRecoveryCoordinator coordinator = Create();
        GatewayRecoveryCommandResult accepted = coordinator.Start(Id, restart: true);
        Assert.Equal("queued", accepted.Outcome);
        Assert.False(accepted.Operation!.DoctorCompleted);
        Assert.Equal(Id, coordinator.Start(Id, restart: true).Operation!.Id);
        Assert.Equal(Id, coordinator.Start(OtherId, restart: true).Operation!.Id);
        Assert.Equal("operation-conflict", coordinator.Start(Id, restart: false).Reason);
        Assert.Equal(1, _starts);

        GatewayRecoveryCommandResult finished = await coordinator.RunAsync(Id, CancellationToken.None);
        Assert.Equal("blocked", finished.Outcome);
        Assert.Equal("coverage-unverified", finished.Reason);
        Assert.False(finished.Operation!.BackupVerified);
        Assert.False(finished.Operation.DoctorCompleted);
        Assert.False(finished.Operation.AdmissionConfirmed);
        Assert.False(finished.Operation.StartConfirmed);
        Assert.DoesNotContain("do-not-surface", finished.Detail!, StringComparison.Ordinal);
        _ = await coordinator.RunAsync(Id, CancellationToken.None);
        _ = coordinator.Start(Id, restart: true);
        Assert.Equal(1, _prepares);
        Assert.Equal(1, _plans);
        Assert.Equal(1, _starts);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task AcceptedWorkerSurvivesActivationBeforeTheAcceptingProcessReleasesItsLock(int journalAcquisitions)
    {
        GatewayRecoveryCoordinator coordinator = Create(new ActivationHandoffLock(1), new ActivationHandoffLock(journalAcquisitions));
        _ = coordinator.Start(Id, restart: false);

        GatewayRecoveryCommandResult result = await coordinator.RunAsync(Id, CancellationToken.None);

        Assert.Equal("blocked", result.Outcome);
        Assert.Equal("coverage-unverified", result.Reason);
        Assert.Equal(1, _plans);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DefiniteWorkerLaunchFailureIsTerminalAndDoesNotBlockAnotherRequest(bool nativeFailure)
    {
        _workerFailure = nativeFailure ? new Win32Exception(2) : new SessionException("Fixture alias is unavailable.");
        GatewayRecoveryCoordinator coordinator = Create();

        GatewayRecoveryCommandResult failed = coordinator.Start(Id, restart: false);

        Assert.Equal("failed", failed.Outcome);
        Assert.Equal("worker-start-failed", failed.Reason);
        Assert.Equal("finished", failed.Operation!.Phase);
        Assert.Equal("failed", coordinator.Status(Id).Outcome);
        Assert.Equal("failed", coordinator.Start(Id, restart: false).Outcome);
        Assert.Equal(1, _starts);
        _workerFailure = null;
        Assert.Equal("queued", coordinator.Start(OtherId, restart: false).Outcome);
        Assert.Equal(2, _starts);
    }

    [Fact]
    public async Task StatusWaitsForJournalAdmissionAndObservesTheCompletedAtomicWrite()
    {
        var inner = new NamedSessionLock(Path.Combine(_root, "operations"));
        using var requested = new ManualResetEventSlim();
        var journal = new ObservedLock(inner);
        GatewayRecoveryCoordinator coordinator = Create(journal: journal);
        _ = coordinator.Start(Id, restart: false);
        using ISessionLockHandle held = inner.TryAcquire(TimeSpan.Zero)!;
        journal.OnAcquire = requested.Set;
        Task<GatewayRecoveryCommandResult> status = Task.Run(() => coordinator.Status(Id));
        try
        {
            Assert.True(requested.Wait(TimeSpan.FromSeconds(30)));
            Assert.False(status.IsCompleted);
            Store.Write(Store.Read(Id)! with { Phase = "finished", Outcome = "blocked", Reason = "coverage-unverified" });
        }
        finally
        {
            held.Dispose();
        }
        Assert.Equal("blocked", (await status.WaitAsync(TimeSpan.FromSeconds(30))).Outcome);
    }

    private sealed class ObservedLock(ISessionLock inner) : ISessionLock
    {
        public Action? OnAcquire { get; set; }

        public ISessionLockHandle? TryAcquire(TimeSpan timeout)
        {
            OnAcquire?.Invoke();
            return inner.TryAcquire(timeout);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrdinaryStopIsIndependentOfBusyOrUnreadableRecoveryJournals(bool unreadable)
    {
        var backend = new FakeMxcSessionClient();
        HostPaths paths = HostPaths.ForRoot(Path.Combine(_root, "state"), "OpenClaw.Gateway_test");
        SessionRuntime session = SessionRuntime.Create(
            paths, () => throw new InvalidOperationException("The backend is injected."), _root, _ => { }, backend);
        GatewayRuntime runtime = GatewayRuntime.Create(new HostOptions(_root, null, []), paths, session, _ => { });
        string directory = Path.Combine(paths.StateRoot, "recovery-operations");
        Directory.CreateDirectory(directory);
        using ISessionLockHandle? held = unreadable ? null : new NamedSessionLock(directory).TryAcquire(TimeSpan.Zero);
        if (unreadable)
        {
            File.WriteAllText(Path.Combine(directory, $"{Id}.json"), "{");
        }

        GatewayStopResult result = await runtime.Controller.StopAsync("unused", CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.False(result.Stopped);
        Assert.Empty(backend.Calls);
    }

    private sealed class ActivationHandoffLock(int acceptingAcquisitions) : ISessionLock
    {
        private readonly AlwaysFreeLock _inner = new();
        private bool _handedOff;

        public ISessionLockHandle? TryAcquire(TimeSpan timeout)
        {
            if (!_handedOff && _inner.TotalAcquisitions >= acceptingAcquisitions)
            {
                _handedOff = true;
                if (timeout == TimeSpan.Zero)
                {
                    return null;
                }
            }
            return _inner.TryAcquire(timeout);
        }
    }

    [Fact]
    public void LostAcknowledgementKeepsTheSameIdAndDoesNotLaunchAgain()
    {
        _loseAcknowledgement = true;
        GatewayRecoveryCoordinator coordinator = Create();

        Assert.Equal("unknown", coordinator.Start(Id, restart: false).Outcome);
        Assert.Equal("unknown", coordinator.Status(Id).Outcome);
        Assert.Equal("unknown", coordinator.Start(Id, restart: false).Outcome);
        Assert.Equal(1, _starts);
        Assert.NotNull(Store.Read(Id));
    }

    [Fact]
    public async Task OldPayloadNeverPreparesOrProbesAnUnknownDoctorCommand()
    {
        _capability = false;
        GatewayRecoveryCoordinator coordinator = Create();
        _ = coordinator.Start(Id, restart: true);

        GatewayRecoveryCommandResult result = await coordinator.RunAsync(Id, CancellationToken.None);

        Assert.Equal("payload-unsupported", result.Reason);
        Assert.Equal(0, _plans);
        Assert.Equal(0, _prepares);
        Assert.False(result.Operation!.DoctorCompleted);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("not json")]
    [InlineData("""{"schema":"openclaw.doctor.update-phase.v99","result":"completed"}""")]
    [InlineData("""{"schema":"openclaw.doctor.update-phase.v1","result":"completed"}""")]
    public async Task MalformedOrUnrecognizedPlansNeverBecomeRepairSuccess(string receipt)
    {
        _receipt = receipt;
        GatewayRecoveryCoordinator coordinator = Create();
        _ = coordinator.Start(Id, restart: true);

        GatewayRecoveryCommandResult result = await coordinator.RunAsync(Id, CancellationToken.None);

        Assert.NotEqual("completed", result.Outcome);
        Assert.False(result.Operation!.BackupVerified);
        Assert.False(result.Operation.DoctorCompleted);
        Assert.False(result.Operation.StartConfirmed);
    }

    [Fact]
    public async Task TargetChangesExpireAnAcceptedOperationBeforePreparingOrPlanning()
    {
        GatewayRecoveryCoordinator coordinator = Create();
        _ = coordinator.Start(Id, restart: true);
        _target = _target! with { Generation = "replacement" };

        Assert.Equal("expired", coordinator.Status(Id).Outcome);
        GatewayRecoveryCommandResult result = await coordinator.RunAsync(Id, CancellationToken.None);

        Assert.Equal("expired", result.Outcome);
        Assert.Equal(0, _plans);
        Assert.Equal(0, _prepares);
    }

    [Fact]
    public async Task RevokingStartDoesNotClaimToCancelOrRollBackMigration()
    {
        GatewayRecoveryCoordinator coordinator = Create();
        _ = coordinator.Start(Id, restart: true);

        GatewayRecoveryCommandResult revoked = coordinator.CancelStart(Id);
        GatewayRecoveryCommandResult finished = await coordinator.RunAsync(Id, CancellationToken.None);

        Assert.True(revoked.Operation!.StartRevoked);
        Assert.Equal("queued", revoked.Outcome);
        Assert.True(finished.Operation!.StartRevoked);
        Assert.Equal("coverage-unverified", finished.Reason);
        Assert.False(finished.Operation.StartConfirmed);
    }

    [Fact]
    public void InterruptedWorkerIsUnknownAndNeverReplayed()
    {
        GatewayRecoveryCoordinator coordinator = Create();
        _ = coordinator.Start(Id, restart: true);
        Store.Write(Store.Read(Id)! with { Outcome = "running", Phase = "doctor" });
        string before = File.ReadAllText(Path.Combine(_root, "operations", $"{Id}.json"));

        Assert.Equal("unknown", coordinator.Status(Id).Outcome);
        Assert.Equal("unknown", coordinator.Start(Id, restart: true).Outcome);
        Assert.Equal(1, _starts);
        Assert.Equal(before, File.ReadAllText(Path.Combine(_root, "operations", $"{Id}.json")));
    }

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

        PassiveStatusCommandResult result = GatewayRecoveryRuntime.ReadPassive(
            runtime, new HostOptions(_root, null, []), _ => { });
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
    public async Task PassiveStatusProjectsOnlyTheCurrentExactTarget(bool currentTarget)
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
        GatewayRecoveryTarget target = GatewayRecoveryRuntime.ReadTarget(runtime, options)!;
        var store = new GatewayRecoveryOperationStore(Path.Combine(runtime.Paths.StateRoot, "recovery-operations"));
        store.Write(new GatewayRecoveryOperation
        {
            Id = Id,
            Target = currentTarget ? target : target with { Generation = "old-generation" },
            Outcome = "blocked",
            Phase = "finished",
            Reason = "coverage-unverified"
        });
        backend.Calls.Clear();

        PassiveStatusCommandResult result = GatewayRecoveryRuntime.ReadPassive(runtime, options, _ => { });

        Assert.Equal(target, result.Host.Target);
        Assert.Equal(currentTarget ? Id : null, result.Host.OperationId);
        Assert.Equal(currentTarget, result.Host.Operation is not null);
        Assert.Empty(backend.Calls);
    }

    [Fact]
    public void BusyPassiveSnapshotNeverProjectsAnOperationOrStartsTheBackend()
    {
        var backend = new FakeMxcSessionClient();
        SessionRuntime runtime = SessionRuntime.Create(
            HostPaths.ForRoot(Path.Combine(_root, "state"), "OpenClaw.Gateway_test"),
            () => throw new InvalidOperationException("backend must not load"),
            _root, _ => { }, backend, lifecycleLock: new NeverFreeLock());

        PassiveStatusCommandResult result = GatewayRecoveryRuntime.ReadPassive(
            runtime, new HostOptions(_root, null, []), _ => { });

        Assert.Equal("lifecycle-busy", result.Host.Reason);
        Assert.Null(result.Host.Operation);
        Assert.Null(result.Host.Target);
        Assert.Empty(backend.Calls);
        Assert.False(Directory.Exists(runtime.Paths.StateRoot));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}

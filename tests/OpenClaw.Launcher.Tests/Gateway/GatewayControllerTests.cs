using System.ComponentModel;
using OpenClaw.Launcher.Gateway;
using OpenClaw.SessionHost;
using OpenClaw.Launcher.Mxc;
using OpenClaw.Launcher.Session;
using OpenClaw.Launcher.Tests.Session;
using OpenClaw.SessionProtocol;

namespace OpenClaw.Launcher.Tests.Gateway;

/// <summary>
/// A gateway client whose observations are dictated by the test, so the
/// controller's decisions can be driven through every state the guest can
/// report.
/// </summary>
internal sealed class FakeSessionGatewayClient : ISessionGatewayClient
{
    public List<string> Calls { get; } = [];

    public SessionInspectResult Inspection { get; set; } = new();

    /// <summary>
    /// Observations to return in order, one per inspection, before falling back
    /// to <see cref="Inspection"/>. Lets a test drive a gateway that binds only
    /// after several checks.
    /// </summary>
    public Queue<SessionInspectResult> InspectionSequence { get; } = new();

    /// <summary>
    /// Runs inside each inspection, so a test can make the exchange take time
    /// or end by throwing.
    /// </summary>
    public Action? DuringInspection { get; set; }

    public SessionInspectResult? StopResult { get; set; }

    public GatewayStartOutcome StartOutcome { get; set; } = new(
        1234,
        new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero),
        "status.json",
        "gateway.log");

    public Exception? StartFailure { get; set; }

    public GatewayStartRequest? StartRequest { get; private set; }

    public Task<GatewayStartOutcome> StartAsync(
        SessionRecord session,
        GatewayStartRequest request,
        CancellationToken cancellationToken)
    {
        Calls.Add("start");
        StartRequest = request;
        return StartFailure is null
            ? Task.FromResult(StartOutcome)
            : Task.FromException<GatewayStartOutcome>(StartFailure);
    }

    public Task<SessionInspectResult> InspectAsync(
        SessionRecord session,
        GatewayRecord gateway,
        string helperPath,
        CancellationToken cancellationToken)
    {
        Calls.Add($"inspect:{gateway.ProcessId}");
        DuringInspection?.Invoke();
        return Task.FromResult(
            InspectionSequence.Count > 0 ? InspectionSequence.Dequeue() : Inspection);
    }

    public Task<SessionInspectResult> StopAsync(
        SessionRecord session,
        GatewayRecord gateway,
        string helperPath,
        CancellationToken cancellationToken)
    {
        Calls.Add($"stop:{gateway.ProcessId}");
        return Task.FromResult(StopResult ?? new SessionInspectResult());
    }
}

public sealed class GatewayControllerTests : IDisposable
{
    private readonly string _root = TestDirectory.Create();

    [Fact]
    public async Task SessionGatewayLaunchPrefixesPathWithTheAgentNodeDirectory()
    {
        string workspace = Path.Combine(_root, "workspace");
        Directory.CreateDirectory(workspace);
        string packagedHelper = Path.Combine(_root, "openclaw-session-host.exe");
        await File.WriteAllTextAsync(packagedHelper, "helper");
        string stagedHelper = SessionHelperStager.Stage(packagedHelper, workspace);
        SessionLaunchRequest? delivered = null;
        var backend = new FakeMxcSessionClient();
        backend.ExecuteBehavior = request =>
        {
            string requestPath = Directory.GetFiles(workspace, "gateway-*.json")
                .Single(path => !path.EndsWith(".result.json", StringComparison.Ordinal));
            delivered = SessionLaunchProtocol.ReadRequest(File.ReadAllText(requestPath));
            File.WriteAllText(
                SessionLaunchProtocol.ResultPathFor(requestPath),
                SessionLaunchProtocol.SerializeResult(new SessionLaunchResult
                {
                    RequestId = delivered.RequestId,
                    Launched = true,
                    ProcessId = 1234,
                    ProcessStartTimeUtc = DateTimeOffset.UtcNow
                }));
            return Task.FromResult(new MxcExecutionResult(0, string.Empty, string.Empty));
        };
        var client = new SessionGatewayClient(backend, _ => { });
        string nodePath = Path.Combine(
            workspace, "agent", "NodeJS", "node-v24", "node.exe");

        await client.StartAsync(
            new SessionRecord
            {
                SchemaVersion = SessionStateStore.CurrentSchemaVersion,
                SandboxId = "iso:test",
                ApplicationId = "PFN:test",
                WorkspacePath = workspace,
                Generation = "test-generation",
                CreatedUtc = DateTimeOffset.UtcNow
            },
            new GatewayStartRequest(
                stagedHelper,
                nodePath,
                Path.Combine(_root, "app"),
                null),
            CancellationToken.None);

        Assert.NotNull(delivered);
        Assert.Equal(Path.GetDirectoryName(nodePath), delivered.PathPrefix);
    }
    private readonly FakeSessionGatewayClient _client = new();
    private readonly FakeMxcSessionClient _backend = new();
    private readonly List<string> _log = [];
    private const string ApplicationId = "PFN:OpenClaw.Gateway_test";

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private GatewayStateStore Store => new(Path.Combine(_root, "gateway.json"));

    private SessionCoordinator CreateSessions() =>
        new(
            _backend,
            new SessionStateStore(Path.Combine(_root, "session.json")),
            new AlwaysFreeLock(),
            ApplicationId,
            _ => { });

    private GatewayController CreateController(
        GatewayStateStore? store = null,
        TimeProvider? clock = null,
        ISessionLock? lifecycleLock = null,
        Func<SessionRecord, CancellationToken, Task>? prepareArtifacts = null)
    {
        var sessionStore = new SessionStateStore(Path.Combine(_root, "session.json"));
        if (sessionStore.Read(ApplicationId).Fault == SessionStateFault.Missing)
        {
            sessionStore.Write(new SessionRecord
            {
                ApplicationId = ApplicationId,
                SandboxId = "iso:sandbox1",
                WorkspacePath = _root,
                Generation = "test-generation",
                CreatedUtc = DateTimeOffset.UnixEpoch
            });
        }
        SessionCoordinator sessions = CreateSessions();
        return new GatewayController(
            sessions,
            _client,
            store ?? Store,
            _ => Task.FromResult(new GatewayStartRequest(
                HelperPath: Path.Combine(_root, "openclaw-session-host.exe"),
                NodePath: @"C:\Program Files\nodejs\node.exe",
                ApplicationDirectory: Path.Combine(_root, "app"),
                Port: null)),
            _log.Add,
            () => sessions.GetRecordedStatus().Record ?? throw new SessionException("Run setup."),
            lifecycleLock ?? new AlwaysFreeLock(),
            _ => { },
            (_, _) => Task.CompletedTask,
            clock,
            prepareArtifacts);
    }

    private static SessionInspectResult Healthy() => new()
    {
        ProcessFound = true,
        StartTimeMatches = true,
        PortListening = true,
        ListenerOwned = true,
        ListeningPorts = [18789]
    };

    [Fact]
    public void RuntimeDefaultsTheGatewayWorkingDirectoryToTheSessionWorkspace()
    {
        string workspace = Path.Combine(_root, "workspace");
        var configuration = new GatewayConfigurationStore(Path.Combine(_root, "gateway-config.json"));

        GatewayLaunchConfiguration launch = GatewayRuntime.ResolveLaunchConfiguration(
            configuration,
            new SessionRecord { WorkspacePath = workspace },
            static _ => null);

        Assert.Equal(workspace, launch.WorkingDirectory);
    }

    // The user has to be told where their gateway actually is. OpenClaw picks
    // the port from its own configuration, so only the observed value is true.
    [Fact]
    public async Task StartReportsTheObservedPortRatherThanAnAssumedOne()
    {
        _client.Inspection = Healthy();

        GatewayStartResult result = await CreateController()
            .StartAsync("helper.exe", CancellationToken.None);

        Assert.Null(result.Record.Port);
        Assert.Equal([18789], result.Record.ObservedPorts);
        Assert.Contains("port 18789", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunningCompletionRunsBeforeTheLifecycleLockIsReleased()
    {
        _client.Inspection = Healthy();
        var lifecycleLock = new TrackingLock();
        bool callbackObservedHeldLock = false;

        await CreateController(lifecycleLock: lifecycleLock)
            .StartAsync(
                "helper.exe",
                CancellationToken.None,
                onRunningUnderLock: _ =>
                    callbackObservedHeldLock = lifecycleLock.IsHeld);

        Assert.True(callbackObservedHeldLock);
        Assert.False(lifecycleLock.IsHeld);
    }

    // A pinned port the gateway is not on means OpenClaw's configuration moved
    // it. Reporting that as healthy would send the user to the wrong place.
    [Fact]
    public async Task APinnedPortTheGatewayIsNotOnIsReportedAsUnhealthy()
    {
        RecordGateway();
        Store.Write(Store.Read().Record! with { Port = 9100 });
        _client.Inspection = Healthy() with { ListenerOwned = false };

        GatewayStatusReport report = await CreateController()
            .GetStatusAsync("helper.exe", CancellationToken.None);

        Assert.Equal(GatewayState.Unhealthy, report.State);
        Assert.Contains("18789", report.Detail!, StringComparison.Ordinal);
        Assert.Contains("gateway.port", report.Detail!, StringComparison.Ordinal);
    }

    private void RecordGateway(int processId = 1234, bool autostartDisabled = false) =>
        Store.Write(new GatewayRecord
        {
            SandboxId = "iso:sandbox1",
            ProcessId = processId,
            ProcessStartTimeUtc = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero),
            Port = null,
            StatusPath = "status.json",
            AutostartDisabled = autostartDisabled
        });

    private void RecordPendingGateway(int processId = 0) =>
        Store.Write(new GatewayRecord
        {
            SandboxId = "iso:sandbox1",
            ProcessId = processId,
            LaunchPending = true,
            ProcessStartTimeUtc = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero),
            Port = null,
            StatusPath = "status.json"
        });

    [Fact]
    public void SupersededSessionReconciliationRemovesOnlyTheMatchingGatewayRecord()
    {
        RecordGateway();

        bool removed = Store.ClearForSupersededSession("iso:sandbox1");

        Assert.True(removed);
        Assert.Equal(GatewayStateFault.Missing, Store.Read().Fault);
    }

    [Fact]
    public void SupersededSessionReconciliationPreservesAnUnknownGatewayRecord()
    {
        RecordGateway();

        bool removed = Store.ClearForSupersededSession("iso:stale-sandbox");

        Assert.False(removed);
        Assert.Equal("iso:sandbox1", Store.Read().Record!.SandboxId);
    }

    [Fact]
    public async Task StatusReportsNotStartedWithoutProvisioningASession()
    {
        GatewayStatusReport report = await CreateController()
            .GetStatusAsync("helper.exe", CancellationToken.None);

        Assert.Equal(GatewayState.NotStarted, report.State);
        Assert.Empty(_backend.Calls);
        Assert.Empty(_client.Calls);
    }

    [Fact]
    public async Task StatusReportsARunningGateway()
    {
        _client.Inspection = Healthy();
        GatewayController controller = CreateController();
        await controller.StartAsync("helper.exe", CancellationToken.None);

        GatewayStatusReport report =
            await controller.GetStatusAsync("helper.exe", CancellationToken.None);

        Assert.Equal(GatewayState.Running, report.State);
    }

    [Fact]
    public async Task RunningStatusCarriesTheGuestListenerAndRecordedAgentIdentity()
    {
        var controller = CreateController();
        var sessionStore = new SessionStateStore(Path.Combine(_root, "session.json"));
        SessionRecord session = sessionStore.Read(ApplicationId).Record!;
        sessionStore.Write(session with
        {
            AgentUserSid = "S-1-5-21-1111111111-2222222222-3333333333-1001"
        });
        var listener = new SessionOwnedListener
        {
            Port = 18789,
            ProcessId = 4321,
            ProcessStartTimeUtc = new DateTimeOffset(2026, 9, 29, 12, 0, 0, TimeSpan.Zero),
            SequenceNumber = 77
        };
        _client.Inspection = Healthy() with { OwnedListeners = [listener] };
        await controller.StartAsync("helper.exe", CancellationToken.None);

        GatewayStatusReport report = await controller.GetStatusAsync("helper.exe", CancellationToken.None);

        Assert.Equal(GatewayState.Running, report.State);
        Assert.Equal("iso:sandbox1", report.SandboxId);
        Assert.Equal("S-1-5-21-1111111111-2222222222-3333333333-1001", report.AgentUserSid);
        Assert.Equal([listener], report.OwnedListeners);
    }

    [Fact]
    public async Task ARecordedGatewayThatIsGoneIsReportedAsStopped()
    {
        // Stopping the session terminates detached work silently, so a record
        // routinely outlives the process it describes.
        _client.Inspection = Healthy();
        GatewayController controller = CreateController();
        await controller.StartAsync("helper.exe", CancellationToken.None);
        _client.Inspection = new SessionInspectResult();

        GatewayStatusReport report =
            await controller.GetStatusAsync("helper.exe", CancellationToken.None);

        Assert.Equal(GatewayState.Stopped, report.State);
    }

    // The gateway log lives inside the session, on a path the user cannot open
    // from the host, so the reason has to travel with a route to the evidence
    // rather than with an address that leads nowhere.
    [Fact]
    public async Task AStoppedGatewayReportsTheSupervisorReasonAndHowToGetTheLog()
    {
        RecordGateway();
        Store.Write(Store.Read().Record! with { LogPath = @"C:\Users\guest\gateway.log" });
        _client.Inspection = new SessionInspectResult
        {
            SupervisorDetail = "the application exited with code 78"
        };

        GatewayStatusReport report = await CreateController()
            .GetStatusAsync("helper.exe", CancellationToken.None);

        Assert.Equal(GatewayState.Stopped, report.State);
        Assert.Contains("the application exited with code 78", report.Detail!, StringComparison.Ordinal);
        Assert.Contains("clawctl collect-logs", report.Detail!, StringComparison.Ordinal);
        Assert.DoesNotContain(@"C:\Users\guest", report.Detail!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStartupExitReportsTheSupervisorReasonAndHowToGetTheLog()
    {
        _client.Inspection = new SessionInspectResult
        {
            SupervisorDetail = "the application exited with code 78"
        };

        GatewayStartResult result = await CreateController()
            .StartAsync("helper.exe", CancellationToken.None);

        Assert.Equal(GatewayState.Stopped, result.State);
        Assert.Contains("the application exited with code 78", result.Message, StringComparison.Ordinal);
        Assert.Contains("clawctl collect-logs", result.Message, StringComparison.Ordinal);
    }

    // A field bundle showed a start that logged only "Starting the gateway" and
    // then "Host exiting", so it could not say whether the gateway came up or
    // exited, or why. Every start path ends here, so the outcome is logged once.
    [Fact]
    public async Task AStartupExitIsLoggedWithWhatTheUserWasTold()
    {
        _client.Inspection = new SessionInspectResult
        {
            SupervisorDetail = "the application exited with code 1"
        };

        GatewayStartResult result = await CreateController()
            .StartAsync("helper.exe", CancellationToken.None);

        Assert.Contains($"Gateway start finished: Stopped. {result.Message}", _log);
    }

    [Fact]
    public async Task AListeningStartIsLoggedWithItsObservedPort()
    {
        _client.Inspection = Healthy();

        await CreateController().StartAsync("helper.exe", CancellationToken.None);

        Assert.Contains("Gateway start finished: Running. The gateway is running on port 18789.", _log);
    }

    // The supervisor detail is written by the guest. A line break in it must
    // not let the guest append a forged entry to the host log.
    [Fact]
    public async Task GuestTextInAStartOutcomeStaysOnItsOwnLogEntry()
    {
        _client.Inspection = new SessionInspectResult
        {
            SupervisorDetail =
                "the application exited with code 1\r\n2026-09-24T16:30:00Z pid=1 Host exiting.\u001b[2J"
        };

        await CreateController().StartAsync("helper.exe", CancellationToken.None);

        string entry = Assert.Single(
            _log,
            line => line.StartsWith("Gateway start finished:", StringComparison.Ordinal));
        Assert.Contains(
            "exited with code 1 2026-09-24T16:30:00Z pid=1 Host exiting. [2J",
            entry,
            StringComparison.Ordinal);
        Assert.DoesNotContain(entry, character => char.IsControl(character));
    }

    [Fact]
    public async Task ALiveProcessThatIsNotServingIsReportedAsUnhealthy()
    {
        _client.Inspection = Healthy();
        GatewayController controller = CreateController();
        await controller.StartAsync("helper.exe", CancellationToken.None);
        _client.Inspection = Healthy() with { PortListening = false, ListenerOwned = false };

        GatewayStatusReport report =
            await controller.GetStatusAsync("helper.exe", CancellationToken.None);

        Assert.Equal(GatewayState.Unhealthy, report.State);
        Assert.NotNull(report.Detail);
    }

    [Fact]
    public async Task AnUnansweredInspectionIsReportedAsUnknown()
    {
        _client.Inspection = Healthy();
        GatewayController controller = CreateController();
        await controller.StartAsync("helper.exe", CancellationToken.None);
        _client.Inspection = new SessionInspectResult { Error = "no answer" };

        GatewayStatusReport report =
            await controller.GetStatusAsync("helper.exe", CancellationToken.None);

        Assert.Equal(GatewayState.Unknown, report.State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InspectionFailurePreservesUnknownAndReportsOnlyVerifiedHelperAbsence(bool stagedHelperMissing)
    {
        RecordGateway();
        _client.DuringInspection = () => throw (stagedHelperMissing
            ? new StagedSessionHelperMissingException()
            : new SessionException("The launch attempt has no usable supervisor receipt."));
        GatewayStatusReport report = await CreateController().GetStatusAsync("helper.exe", CancellationToken.None);
        Assert.Equal(GatewayState.Unknown, report.State);
        Assert.Equal(stagedHelperMissing ? "staged-helper-missing" : null, report.InspectionReason);
        using var output = new StringWriter();
        ClawCtlJson.WriteResult(output, new GatewayCommandResult(
            "status", report.State, report.Message, report.Detail, 1, InspectionReason: report.InspectionReason));
        using var json = System.Text.Json.JsonDocument.Parse(output.ToString());
        Assert.False(json.RootElement.GetProperty("ok").GetBoolean());
        if (stagedHelperMissing)
        {
            var gateway = json.RootElement.GetProperty("gateway");
            Assert.Equal("unknown", gateway.GetProperty("state").GetString());
            Assert.Equal("staged-helper-missing", gateway.GetProperty("inspectionReason").GetString());
        }
        else
        {
            Assert.False(json.RootElement.TryGetProperty("gateway", out _));
        }
    }

    [Fact]
    public async Task AnUnreadableRecordIsUnknownRatherThanNotStarted()
    {
        string path = Path.Combine(_root, "gateway.json");
        await File.WriteAllTextAsync(path, "{ not json", CancellationToken.None);

        GatewayStatusReport report = await CreateController(new GatewayStateStore(path))
            .GetStatusAsync("helper.exe", CancellationToken.None);

        Assert.Equal(GatewayState.Unknown, report.State);
    }

    // The diagnostic log is where a slow `clawctl open` or `clawctl status` is
    // diagnosed, and an inspection that fails still spent its time.
    [Theory]
    [InlineData(true, "Gateway inspection finished in 2873 ms: Running.")]
    [InlineData(false, "Gateway inspection finished in 2873 ms: Unknown.")]
    public async Task StatusRecordsHowLongTheInspectionTookAndWhatItFound(
        bool answered,
        string expected)
    {
        RecordGateway();
        var clock = new ManualMonotonicTimeProvider();
        _client.Inspection = answered
            ? Healthy()
            : new SessionInspectResult { Error = "no answer" };
        _client.DuringInspection = () => clock.Advance(TimeSpan.FromMilliseconds(2873));

        await CreateController(clock: clock)
            .GetStatusAsync("helper.exe", CancellationToken.None);

        Assert.Equal([expected], _log);
    }

    // Cancelling a slow `clawctl status` or `clawctl open` during the
    // inspection still spent that time, and the caller must still observe the
    // original cancellation.
    [Fact]
    public async Task ACancelledInspectionRecordsItsDurationAndPropagatesUnchanged()
    {
        RecordGateway();
        var clock = new ManualMonotonicTimeProvider();
        using var cancellation = new CancellationTokenSource();
        var canceled = new OperationCanceledException(cancellation.Token);
        _client.DuringInspection = () =>
        {
            clock.Advance(TimeSpan.FromMilliseconds(4100));
            cancellation.Cancel();
            throw canceled;
        };

        OperationCanceledException thrown = await Assert.ThrowsAsync<OperationCanceledException>(
            () => CreateController(clock: clock)
                .GetStatusAsync("helper.exe", cancellation.Token));

        Assert.Same(canceled, thrown);
        Assert.Equal(
            ["Gateway inspection failed after 4100 ms (OperationCanceledException)."],
            _log);
    }

    // A report decided before any inspection spent no time in the session, so
    // a timing line there would send a slow-command investigation astray.
    [Theory]
    [InlineData("no gateway record", "NotStarted")]
    [InlineData("unreadable gateway record", "Unknown")]
    [InlineData("unconfirmed launch", "Unknown")]
    [InlineData("unrecorded session", "Unknown")]
    [InlineData("different session", "Unknown")]
    public async Task StatusDecidedWithoutAnInspectionRecordsNoTiming(
        string condition,
        string state)
    {
        switch (condition)
        {
            case "unreadable gateway record":
                await File.WriteAllTextAsync(Path.Combine(_root, "gateway.json"), "{ not json");
                break;
            case "unconfirmed launch":
                RecordPendingGateway();
                break;
            case "unrecorded session":
                RecordGateway();
                await File.WriteAllTextAsync(Path.Combine(_root, "session.json"), "{ not json");
                break;
            case "different session":
                RecordGateway();
                Store.Write(Store.Read().Record! with { SandboxId = "iso:other" });
                break;
        }

        GatewayStatusReport report = await CreateController()
            .GetStatusAsync("helper.exe", CancellationToken.None);

        Assert.Equal(state, report.State.ToString());
        Assert.Empty(_client.Calls);
        Assert.Empty(_log);
    }

    [Fact]
    public async Task StartingRecordsTheSupervisorIdentityAndItsPort()
    {
        _client.Inspection = Healthy();

        GatewayStartResult result = await CreateController()
            .StartAsync("helper.exe", CancellationToken.None);

        Assert.Equal(GatewayState.Running, result.State);
        Assert.False(result.AlreadyRunning);
        Assert.Equal(_client.StartOutcome.ProcessId, result.Record.ProcessId);
        Assert.Equal(
            _client.StartOutcome.ProcessStartTimeUtc,
            result.Record.ProcessStartTimeUtc);
        Assert.Null(result.Record.Port);
    }

    [Fact]
    public async Task StartingUsesThePreparedSessionWithoutProvisioning()
    {
        _client.Inspection = Healthy();

        await CreateController().StartAsync("helper.exe", CancellationToken.None);

        Assert.DoesNotContain("provision", _backend.Calls);
        Assert.Contains("start:iso:sandbox1", _backend.Calls);
    }

    [Fact]
    public async Task ASecondStartDoesNotStartASecondGateway()
    {
        _client.Inspection = Healthy();
        GatewayController controller = CreateController();
        await controller.StartAsync("helper.exe", CancellationToken.None);

        GatewayStartResult result =
            await controller.StartAsync("helper.exe", CancellationToken.None);

        Assert.True(result.AlreadyRunning);
        Assert.Single(_client.Calls, call => call == "start");
    }

    [Fact]
    public async Task AnAmbiguousPendingGatewayIsNotReplacedOrStopped()
    {
        RecordPendingGateway(processId: 1234);

        SessionException exception = await Assert.ThrowsAsync<SessionException>(
            () => CreateController().StartAsync("helper.exe", CancellationToken.None));

        Assert.Contains("teardown --force", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(
            _client.Calls,
            call => call == "start" || call.StartsWith("stop:", StringComparison.Ordinal));
        Assert.True(Store.Read().Record!.LaunchPending);
    }

    [Fact]
    public async Task AGatewayThatIsNoLongerRunningIsReplaced()
    {
        _client.Inspection = Healthy();
        GatewayController controller = CreateController();
        await controller.StartAsync("helper.exe", CancellationToken.None);
        _client.Inspection = new SessionInspectResult();

        GatewayStartResult result =
            await controller.StartAsync("helper.exe", CancellationToken.None);

        Assert.False(result.AlreadyRunning);
        Assert.Equal(2, _client.Calls.Count(call => call == "start"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeniedPidRecoveryRequiresIdentityEvidenceBeforeReplacingTheGateway(bool sameIdentity)
    {
        _client.Inspection = Healthy();
        var controller = CreateController();
        await controller.StartAsync("helper.exe", CancellationToken.None);
        var recorded = Store.Read().Record!;
        string persisted = File.ReadAllText(Path.Combine(_root, "gateway.json"));
        var request = new SessionInspectRequest
        {
            RequestId = "denied-controller",
            ProcessId = recorded.ProcessId,
            ProcessStartTimeUtc = recorded.ProcessStartTimeUtc
        };
        _client.InspectionSequence.Enqueue(SessionInspector.ReconcileAccessDenied(
            request, new Win32Exception(5), () => new Dictionary<int, DateTimeOffset>
            {
                [recorded.ProcessId] = sameIdentity
                    ? recorded.ProcessStartTimeUtc
                    : DateTimeOffset.UnixEpoch
            }));

        if (sameIdentity)
        {
            await Assert.ThrowsAsync<SessionException>(() =>
                controller.StartAsync("helper.exe", CancellationToken.None));
            Assert.Equal(persisted, File.ReadAllText(Path.Combine(_root, "gateway.json")));
        }
        else
        {
            var result = await controller.StartAsync("helper.exe", CancellationToken.None);
            Assert.Equal(GatewayState.Running, result.State);
        }
        Assert.Equal(sameIdentity ? 1 : 2, _client.Calls.Count(call => call == "start"));
        Assert.DoesNotContain(_client.Calls, call => call.StartsWith("stop:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ASecondGatewayIsNotStartedBesideOneThatCannotBeObserved()
    {
        // Two processes contending for one port is worse than refusing to act.
        _client.Inspection = Healthy();
        GatewayController controller = CreateController();
        await controller.StartAsync("helper.exe", CancellationToken.None);
        _client.Inspection = new SessionInspectResult { Error = "no answer" };

        await Assert.ThrowsAsync<SessionException>(
            () => controller.StartAsync("helper.exe", CancellationToken.None));
        Assert.Single(_client.Calls, call => call == "start");
    }

    [Fact]
    public async Task AnExplicitAutostartChoiceSurvivesARestart()
    {
        // A later manual start must not quietly re-enable what the user turned
        // off.
        RecordGateway(autostartDisabled: true);
        _client.Inspection = new SessionInspectResult();

        GatewayStartResult result = await CreateController()
            .StartAsync("helper.exe", CancellationToken.None);

        Assert.True(result.Record.AutostartDisabled);
    }

    [Fact]
    public async Task RestartArtifactPreparationFailurePreservesRunningGatewayAndRecord()
    {
        RecordGateway(autostartDisabled: true);
        _client.Inspection = Healthy();
        string before = File.ReadAllText(Path.Combine(_root, "gateway.json"));
        var failure = new SessionException("Package artifacts could not be prepared.");
        var controller = CreateController(prepareArtifacts: (_, _) => throw failure);

        Assert.Same(failure, await Assert.ThrowsAsync<SessionException>(() =>
            controller.RestartAsync("helper.exe", CancellationToken.None)));
        Assert.DoesNotContain(_client.Calls, call => call.StartsWith("stop:", StringComparison.Ordinal));
        Assert.DoesNotContain("start", _client.Calls);
        Assert.Equal(before, File.ReadAllText(Path.Combine(_root, "gateway.json")));
    }

    [Fact]
    public async Task RestartPreparesReplacementArtifactsOnlyOnceBeforeStopping()
    {
        RecordGateway(autostartDisabled: true);
        _client.Inspection = Healthy();
        var controller = CreateController(prepareArtifacts: (_, _) =>
        {
            _client.Calls.Add("prepare-artifacts");
            return Task.CompletedTask;
        });

        GatewayRestartResult result = await controller.RestartAsync("helper.exe", CancellationToken.None);
        Assert.True(result.Stop.Stopped);
        Assert.Equal(GatewayState.Running, result.Start!.State);
        Assert.True(result.Start.Record.AutostartDisabled);
        Assert.Equal(["prepare-artifacts", "inspect:1234", "stop:1234", "start", "inspect:1234"], _client.Calls);
    }

    [Fact]
    public async Task StoppingEndsTheGatewayAndClearsItsRecord()
    {
        _client.Inspection = Healthy();
        GatewayController controller = CreateController();
        await controller.StartAsync("helper.exe", CancellationToken.None);

        GatewayStopResult result =
            await controller.StopAsync("helper.exe", CancellationToken.None);

        Assert.True(result.Stopped);
        Assert.Contains(
            _client.Calls,
            call => call.StartsWith("stop:", StringComparison.Ordinal));
        Assert.Equal(GatewayStateFault.Missing, Store.Read().Fault);
    }

    [Fact]
    public async Task StoppingNothingIsNotAFailure()
    {
        GatewayStopResult result = await CreateController()
            .StopAsync("helper.exe", CancellationToken.None);

        Assert.False(result.Stopped);
        Assert.DoesNotContain(
            _client.Calls,
            call => call.StartsWith("stop:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NothingIsTerminatedWhenIdentityCannotBeEstablished()
    {
        _client.Inspection = Healthy();
        GatewayController controller = CreateController();
        await controller.StartAsync("helper.exe", CancellationToken.None);
        _client.Inspection = new SessionInspectResult { Error = "no answer" };

        GatewayStopResult result =
            await controller.StopAsync("helper.exe", CancellationToken.None);

        Assert.False(result.Stopped);
        Assert.DoesNotContain(
            _client.Calls,
            call => call.StartsWith("stop:", StringComparison.Ordinal));

        // The record survives, because the gateway it names may still be running.
        Assert.NotNull(Store.Read().Record);
    }

    [Fact]
    public async Task AReusedIdentifierIsNotTerminated()
    {
        // The recorded identifier now belongs to an unrelated process.
        _client.Inspection = Healthy();
        GatewayController controller = CreateController();
        await controller.StartAsync("helper.exe", CancellationToken.None);
        _client.Inspection = new SessionInspectResult
        {
            ProcessFound = true,
            StartTimeMatches = false
        };

        GatewayStopResult result =
            await controller.StopAsync("helper.exe", CancellationToken.None);

        Assert.False(result.Stopped);
        Assert.DoesNotContain(
            _client.Calls,
            call => call.StartsWith("stop:", StringComparison.Ordinal));
        Assert.Equal(GatewayStateFault.Missing, Store.Read().Fault);
    }

    [Fact]
    public async Task StoppingDoesNotRemoveTheSession()
    {
        // Stop preserves the user's provisioned session and guest profile.
        _client.Inspection = Healthy();
        GatewayController controller = CreateController();
        await controller.StartAsync("helper.exe", CancellationToken.None);

        await controller.StopAsync("helper.exe", CancellationToken.None);

        Assert.DoesNotContain(
            _backend.Calls,
            call => call.StartsWith("deprovision:", StringComparison.Ordinal));
    }

    private sealed class TrackingLock : ISessionLock
    {
        public bool IsHeld { get; private set; }

        public ISessionLockHandle? TryAcquire(TimeSpan timeout)
        {
            Assert.False(IsHeld);
            IsHeld = true;
            return new Handle(this);
        }

        private sealed class Handle(TrackingLock owner) : ISessionLockHandle
        {
            private TrackingLock? _owner = owner;

            public void Dispose()
            {
                TrackingLock? current = Interlocked.Exchange(ref _owner, null);
                current?.IsHeld = false;
            }
        }
    }
}

public sealed class GatewayStateStoreTests : IDisposable
{
    private readonly string _root = TestDirectory.Create();

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private GatewayStateStore Store => new(Path.Combine(_root, "gateway.json"));

    private static GatewayRecord Record() => new()
    {
        SandboxId = "sandbox-1",
        ProcessId = 42,
        ProcessStartTimeUtc = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero),
        Port = 9100,
        StatusPath = "status.json"
    };

    [Fact]
    public void ARecordRoundTripsWithItsProcessIdentity()
    {
        Store.Write(Record());

        GatewayRecord? read = Store.Read().Record;

        Assert.NotNull(read);
        Assert.Equal(42, read.ProcessId);
        Assert.Equal(Record().ProcessStartTimeUtc, read.ProcessStartTimeUtc);
    }

    [Fact]
    public void AMissingRecordIsDistinctFromAnUnreadableOne()
    {
        Assert.Equal(GatewayStateFault.Missing, Store.Read().Fault);

        File.WriteAllText(Path.Combine(_root, "gateway.json"), "{ not json");

        Assert.Equal(GatewayStateFault.Unreadable, Store.Read().Fault);
    }

    [Fact]
    public void ANewerSchemaIsRefusedRatherThanMisread()
    {
        File.WriteAllText(
            Path.Combine(_root, "gateway.json"),
            """{"schemaVersion":99,"sandboxId":"s","processId":1}""");

        Assert.Equal(GatewayStateFault.UnsupportedSchema, Store.Read().Fault);
    }

    [Fact]
    public void ARecordWithoutAProcessIsIncomplete()
    {
        File.WriteAllText(
            Path.Combine(_root, "gateway.json"),
            """{"schemaVersion":1,"sandboxId":"s","processId":0}""");

        Assert.Equal(GatewayStateFault.Incomplete, Store.Read().Fault);
    }

    [Fact]
    public void ClearingNothingSucceeds()
    {
        Store.Clear();

        Assert.Equal(GatewayStateFault.Missing, Store.Read().Fault);
    }

}

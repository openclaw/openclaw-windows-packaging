using OpenClaw.Launcher.Gateway;
using OpenClaw.Launcher.Mxc;
using OpenClaw.Launcher.Session;
using OpenClaw.Launcher.Tests.Session;
using OpenClaw.SessionProtocol;

namespace OpenClaw.Launcher.Tests.Gateway;

public sealed class SessionGatewayClientTests : IDisposable
{
    private const int PreviousGatewayPid = 999;
    private const int ReplacementGatewayPid = 1234;
    private readonly string _root = TestDirectory.Create();
    private readonly FakeMxcSessionClient _backend = new();

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    // Pending intent remains serializable for explicit teardown recovery; the
    // guest inspector returns an error rather than treating it as absence.
    [Fact]
    public void PendingInspectionRequestIsAcceptedWithoutAProcessIdentity()
    {
        SessionInspectRequest request = SessionInspectProtocol.ReadRequest(
            SessionInspectProtocol.SerializeRequest(new SessionInspectRequest
            {
                RequestId = "request",
                LaunchPending = true
            }));

        Assert.True(request.LaunchPending);
        Assert.Equal(0, request.ProcessId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartUsesTheSharedWorkspaceRatherThanTheHostWorkingDirectory(bool captureMaintenance)
    {
        string workspace = Path.Combine(_root, "shared");
        string helperPath = Path.Combine(_root, "package", "openclaw-session-host.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(helperPath)!);
        File.WriteAllText(helperPath, string.Empty);

        string stagedHelperPath = SessionHelperStager.ResolveStagedPath(workspace);
        Directory.CreateDirectory(Path.GetDirectoryName(stagedHelperPath)!);
        File.WriteAllText(stagedHelperPath, string.Empty);

        SessionLaunchRequest? delivered = null;
        _backend.ExecuteBehavior = _ =>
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
                    ProcessStartTimeUtc = DateTimeOffset.UnixEpoch,
                }));
            return Task.FromResult(new MxcExecutionResult(0, string.Empty, string.Empty));
        };

        await new SessionGatewayClient(_backend, _ => { }).StartAsync(
            new SessionRecord
            {
                SandboxId = "iso:sandbox1",
                WorkspacePath = workspace,
                Generation = "test-generation",
            },
            new GatewayStartRequest(
                helperPath,
                @"C:\agent-node\node.exe",
                @"C:\Package\app",
                Port: null)
            {
                CaptureMaintenance = captureMaintenance
            },
            CancellationToken.None);

        Assert.NotNull(delivered);
        Assert.Equal(workspace, delivered.WorkingDirectory);
        Assert.Equal(captureMaintenance, delivered.CaptureGatewayMaintenance);
        Assert.Equal(captureMaintenance, delivered.Arguments!.Contains("--json", StringComparer.Ordinal));
    }

    // A failing helper writes its reason into the result but no request id.
    // Reporting only the mismatch dropped that reason from both the gateway
    // status detail and the log.
    [Fact]
    public async Task AFailedGuestInspectionKeepsTheGuestsOwnReason()
    {
        string workspace = Path.Combine(_root, "shared");
        string helperPath = Path.Combine(_root, "package", "openclaw-session-host.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(helperPath)!);
        File.WriteAllText(helperPath, string.Empty);
        string stagedHelperPath = SessionHelperStager.ResolveStagedPath(workspace);
        Directory.CreateDirectory(Path.GetDirectoryName(stagedHelperPath)!);
        File.WriteAllText(stagedHelperPath, string.Empty);
        _backend.ExecuteBehavior = _ =>
        {
            string requestPath = Directory.GetFiles(workspace, "inspect-*.json")
                .Single(path => !path.EndsWith(".result.json", StringComparison.Ordinal));
            File.WriteAllText(
                SessionLaunchProtocol.ResultPathFor(requestPath),
                SessionInspectProtocol.SerializeResult(new SessionInspectResult
                {
                    Error = "Access to the gateway status file is denied."
                }));
            return Task.FromResult(new MxcExecutionResult(
                SessionLaunchProtocol.HelperFailureExitCode,
                string.Empty,
                string.Empty));
        };
        List<string> log = [];

        SessionInspectResult result = await new SessionGatewayClient(_backend, log.Add)
            .InspectAsync(
                new SessionRecord
                {
                    SandboxId = "iso:sandbox1",
                    WorkspacePath = workspace,
                    Generation = "test-generation",
                },
                new GatewayRecord { SandboxId = "iso:sandbox1", ProcessId = 1234 },
                helperPath,
                CancellationToken.None);

        Assert.Contains(
            "The guest reported: Access to the gateway status file is denied.",
            result.Error,
            StringComparison.Ordinal);
        Assert.Contains(
            log,
            line => line.StartsWith("Gateway inspection failed: ", StringComparison.Ordinal) &&
                line.Contains("Access to the gateway status file is denied.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RuntimeStartUsesSetupRecordedAgentNodeWithoutHostNodeResolution()
    {
        (SessionLaunchRequest delivered, string agentNodePath, _) =
            await StartGatewayAsync(nativeRootPath: null);

        Assert.Equal(agentNodePath, delivered.Executable);
        Assert.Equal(Path.GetDirectoryName(agentNodePath), delivered.PathPrefix);
        Assert.Equal(
            "enabled",
            delivered.Environment![OpenClawRuntimeEnvironment.GatewayIsolationVariable]);
    }

    // The detached gateway launch is a second guest boundary. The preload must
    // be a Node runtime argument so the gateway's reconstructed agent CLI keeps
    // it, and the staged root must be held for the gateway's lifetime.
    [Fact]
    public async Task ADetachedGatewayLaunchCarriesTheNativeRedirectOnNodeArguments()
    {
        string nativeRootPath = Path.Combine(_root, "agent-native", "content");
        Directory.CreateDirectory(nativeRootPath);

        (SessionLaunchRequest delivered, _, _) = await StartGatewayAsync(nativeRootPath);

        Assert.Equal(nativeRootPath, delivered.NativeRootPath);
        Assert.Equal("--import", delivered.Arguments![0]);
        Assert.Contains(
            OpenClawRuntimeEnvironment.NativeRedirectFileName,
            delivered.Arguments[1],
            StringComparison.Ordinal);
        Assert.EndsWith("openclaw.mjs", delivered.Arguments[2], StringComparison.Ordinal);
        Assert.Equal(["gateway", "run"], delivered.Arguments.Skip(3));
        Assert.Equal(delivered.Arguments.Take(3).Concat(["gateway", "restart-handoff", "consume"]),
            delivered.RestartHandoffArguments);
        Assert.Null(delivered.NodeOptionsSuffix);
        Assert.False(delivered.Environment!.ContainsKey("NODE_OPTIONS"));
    }

    // A session without staged natives must not carry a redirect it cannot use.
    [Fact]
    public async Task AGatewayLaunchWithoutStagedNativesNamesNoRedirect()
    {
        (SessionLaunchRequest delivered, _, _) = await StartGatewayAsync(nativeRootPath: null);

        Assert.Null(delivered.NativeRootPath);
        Assert.Null(delivered.NodeOptionsSuffix);
        Assert.EndsWith("openclaw.mjs", delivered.Arguments![0], StringComparison.Ordinal);
        Assert.Equal([delivered.Arguments[0], "gateway", "restart-handoff", "consume"],
            delivered.RestartHandoffArguments);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RuntimeStartStagesUpdatedHelperWithoutSetupOrIdentityChanges(bool recordedGateway)
    {
        await StartGatewayAsync(nativeRootPath: null, packageUpdated: true, recordedGateway);
    }

    [Fact]
    public async Task RestartAfterUpdateReplacesTheRunningGatewayWithoutRunningSetup()
    {
        (GatewayRuntime runtime, SessionRuntime session) = await CreateGatewayAsync();
        SessionRecord record = session.RequireSetup();
        string workspace = record.WorkspacePath!;
        string previousHelper = WritePreviousHelper(workspace);
        RecordPreviousGateway(session, record, previousHelper);
        string stagedHelper = SessionHelperStager.ResolveStagedPath(workspace);
        string setupBefore = File.ReadAllText(runtime.Paths.SetupStatePath);
        string sessionBefore = File.ReadAllText(runtime.Paths.SessionStatePath);
        string gatewayBefore = File.ReadAllText(runtime.Paths.GatewayStatePath);

        GatewayStatusReport status = await runtime.Controller.GetStatusAsync(runtime.HelperPath, CancellationToken.None);

        Assert.Equal(GatewayState.Unknown, status.State);
        Assert.False(File.Exists(stagedHelper));
        Assert.Equal(gatewayBefore, File.ReadAllText(runtime.Paths.GatewayStatePath));
        Assert.Empty(_backend.Calls);

        bool oldGatewayRunning = true;
        _backend.ExecuteBehavior = request =>
        {
            Assert.Contains(stagedHelper, request.CommandLine, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("current packaged helper", File.ReadAllText(stagedHelper));
            if (TryReportActivation(workspace))
            {
                return GuestSuccess();
            }

            if (FindRequest(workspace, "inspect") is string inspectPath)
            {
                SessionInspectRequest inspection = SessionInspectProtocol.ReadRequest(File.ReadAllText(inspectPath));
                bool running = inspection.ProcessId == PreviousGatewayPid ? oldGatewayRunning : !oldGatewayRunning;
                if (request.CommandLine.Contains("--stop", StringComparison.Ordinal))
                {
                    Assert.Equal(PreviousGatewayPid, inspection.ProcessId);
                    oldGatewayRunning = running = false;
                }
                WriteInspection(inspectPath, inspection.RequestId!, running);
            }
            else
            {
                Assert.False(oldGatewayRunning);
                ReportLaunch(FindRequest(workspace, "gateway")!);
            }
            return GuestSuccess();
        };

        GatewayRestartResult result = await runtime.Controller.RestartAsync(runtime.HelperPath, CancellationToken.None);

        Assert.True(result.Stop.Stopped, result.Stop.Detail);
        Assert.False(oldGatewayRunning);
        Assert.Equal(GatewayState.Running, result.Start!.State);
        Assert.Equal(ReplacementGatewayPid, session.GatewayState.Read().Record!.ProcessId);
        Assert.True(result.Start.Record.AutostartDisabled);
        Assert.Equal("previous helper", File.ReadAllText(previousHelper));
        Assert.Equal(setupBefore, File.ReadAllText(runtime.Paths.SetupStatePath));
        Assert.Equal(sessionBefore, File.ReadAllText(runtime.Paths.SessionStatePath));
        Assert.DoesNotContain("provision", _backend.Calls);
        Assert.Contains("clawctl gateway-service restart", status.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("staging", "could not be staged")]
    [InlineData("setup", "setup is incomplete")]
    [InlineData("runtime", "runtime does not match")]
    [InlineData("activation", "State activation is pending")]
    public async Task FailedRestartPreparationLeavesTheRecordedGatewayUntouched(string failure, string message)
    {
        (GatewayRuntime runtime, SessionRuntime session) = await CreateGatewayAsync();
        SessionRecord record = session.RequireSetup();
        string workspace = record.WorkspacePath!;
        RecordPreviousGateway(session, record, WritePreviousHelper(workspace));
        switch (failure)
        {
            case "staging":
                File.WriteAllText(Path.GetDirectoryName(SessionHelperStager.ResolveStagedPath(workspace))!,
                    "A file blocks creation of the versioned helper directory.");
                break;
            case "setup":
                session.SetupState.Write(session.SetupState.Read(session.ApplicationId).Record! with
                {
                    Phase = SetupPhase.Preparing
                });
                break;
            case "runtime":
                session.SetupState.Write(session.SetupState.Read(session.ApplicationId).Record! with
                {
                    AgentNodeArchive = "previous-node.zip"
                });
                break;
        }
        string gatewayBefore = File.ReadAllText(runtime.Paths.GatewayStatePath);
        _backend.ExecuteBehavior = request =>
        {
            Assert.DoesNotContain("--stop", request.CommandLine, StringComparison.Ordinal);
            Assert.True(TryReportActivation(workspace, pending: true));
            return GuestSuccess();
        };

        SessionException error = await Assert.ThrowsAsync<SessionException>(
            () => runtime.Controller.RestartAsync(runtime.HelperPath, CancellationToken.None));

        Assert.Contains(message, error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(gatewayBefore, File.ReadAllText(runtime.Paths.GatewayStatePath));
        Assert.DoesNotContain("provision", _backend.Calls);
    }

    private async Task<(SessionLaunchRequest Delivered, string AgentNodePath, SessionRuntime Session)>
        StartGatewayAsync(string? nativeRootPath, bool packageUpdated = false, bool recordedGateway = false)
    {
        (GatewayRuntime runtime, SessionRuntime session) = await CreateGatewayAsync(nativeRootPath).ConfigureAwait(false);
        SessionRecord record = session.RequireSetup();
        string workspace = record.WorkspacePath!;
        string stagedHelperPath = SessionHelperStager.ResolveStagedPath(workspace);
        string oldHelperPath = WritePreviousHelper(workspace);
        if (!packageUpdated)
        {
            session.StageHelper(record);
        }
        if (recordedGateway)
        {
            RecordPreviousGateway(session, record, oldHelperPath);
        }
        string setupBefore = File.ReadAllText(runtime.Paths.SetupStatePath);
        string sessionBefore = File.ReadAllText(runtime.Paths.SessionStatePath);

        SessionLaunchRequest? delivered = null;
        _backend.ExecuteBehavior = _ =>
        {
            if (FindRequest(workspace, "inspect") is string inspectPath)
            {
                SessionInspectRequest inspection = SessionInspectProtocol.ReadRequest(File.ReadAllText(inspectPath));
                WriteInspection(inspectPath, inspection.RequestId!, inspection.ProcessId != PreviousGatewayPid);
            }
            else
            {
                delivered = ReportLaunch(FindRequest(workspace, "gateway")!);
            }
            return GuestSuccess();
        };

        if (packageUpdated)
        {
            GatewayStatusReport status = await runtime.Controller.GetStatusAsync(runtime.HelperPath, CancellationToken.None).ConfigureAwait(false);
            Assert.Equal(recordedGateway ? GatewayState.Unknown : GatewayState.NotStarted, status.State);
            Assert.False(File.Exists(stagedHelperPath));
            Assert.Equal(setupBefore, File.ReadAllText(runtime.Paths.SetupStatePath));
            Assert.Equal(sessionBefore, File.ReadAllText(runtime.Paths.SessionStatePath));
        }
        await runtime.Controller.StartAsync(runtime.HelperPath, CancellationToken.None)
            .ConfigureAwait(false);

        Assert.NotNull(delivered);
        Assert.Equal("current packaged helper", File.ReadAllText(stagedHelperPath));
        Assert.Equal("previous helper", File.ReadAllText(oldHelperPath));
        Assert.Equal(setupBefore, File.ReadAllText(runtime.Paths.SetupStatePath));
        Assert.Equal(sessionBefore, File.ReadAllText(runtime.Paths.SessionStatePath));
        Assert.DoesNotContain("provision", _backend.Calls);
        Assert.Equal(recordedGateway, session.GatewayState.Read().Record!.AutostartDisabled);
        return (delivered, Path.Combine(_root, "agent-node", "node.exe"), session);
    }

    private async Task<(GatewayRuntime Runtime, SessionRuntime Session)> CreateGatewayAsync(string? nativeRootPath = null)
    {
        string applicationDirectory = Path.Combine(_root, "app");
        string runtimeDirectory = Path.Combine(_root, "runtime");
        string archivePath = Path.Combine(runtimeDirectory, "node-v24.20.0-win-x64.zip");
        string agentNodePath = Path.Combine(_root, "agent-node", "node.exe");
        Directory.CreateDirectory(applicationDirectory);
        Directory.CreateDirectory(runtimeDirectory);
        await File.WriteAllTextAsync(Path.Combine(applicationDirectory, "openclaw.mjs"), string.Empty)
            .ConfigureAwait(false);
        await File.WriteAllTextAsync(archivePath, string.Empty).ConfigureAwait(false);

        HostPaths paths = HostPaths.ForRoot(_root, "OpenClaw.Gateway_abc123");
        _backend.Metadata = new MxcProvisionMetadata(
            "agent_1",
            "S-1-5-21-0-0-0-1001",
            Path.Combine(_root, "shared"));
        SessionRuntime session = SessionRuntime.Create(
            paths,
            () => throw new InvalidOperationException("Host Node/runtime resolution is not expected."),
            _root,
            _ => { },
            _backend);
        SessionRecord record = await session.Coordinator.EnsureStartedAsync(CancellationToken.None)
            .ConfigureAwait(false);
        session.CompleteSetup(
            record,
            new SessionRuntimeInstallResult
            {
                ExecutablePath = agentNodePath,
                Version = "24.20.0",
                ArchiveName = Path.GetFileName(archivePath),
                NativeRootPath = nativeRootPath,
            },
            startupEnabled: true, applicationDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(session.HelperPath)!);
        await File.WriteAllTextAsync(session.HelperPath, "current packaged helper").ConfigureAwait(false);
        _backend.Calls.Clear();
        GatewayRuntime runtime = GatewayRuntime.Create(
            new HostOptions(applicationDirectory, archivePath, []),
            paths,
            session,
            _ => { });
        return (runtime, session);
    }

    private static string WritePreviousHelper(string workspace)
    {
        string path = Path.Combine(workspace, ".openclaw-session-host", "previous-version", SessionRuntime.HelperFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "previous helper");
        return path;
    }

    private static void RecordPreviousGateway(SessionRuntime session, SessionRecord record, string helperPath) =>
        session.GatewayState.Write(new GatewayRecord
        {
            SandboxId = record.SandboxId,
            ProcessId = PreviousGatewayPid,
            ProcessStartTimeUtc = DateTimeOffset.UnixEpoch,
            HelperPath = helperPath,
            AutostartDisabled = true
        });

    private static string? FindRequest(string workspace, string prefix) =>
        Directory.EnumerateFiles(workspace, $"{prefix}-*.json")
            .SingleOrDefault(path => !path.EndsWith(".result.json", StringComparison.Ordinal));

    private static void WriteInspection(string path, string requestId, bool running) =>
        File.WriteAllText(
            SessionLaunchProtocol.ResultPathFor(path),
            SessionInspectProtocol.SerializeResult(new SessionInspectResult
            {
                RequestId = requestId,
                ProcessFound = running,
                StartTimeMatches = running,
                PortListening = running,
                ListenerOwned = running
            }));

    private static SessionLaunchRequest ReportLaunch(string path)
    {
        SessionLaunchRequest request = SessionLaunchProtocol.ReadRequest(File.ReadAllText(path));
        File.WriteAllText(
            SessionLaunchProtocol.ResultPathFor(path),
            SessionLaunchProtocol.SerializeResult(new SessionLaunchResult
            {
                RequestId = request.RequestId,
                Launched = true,
                ProcessId = ReplacementGatewayPid,
                ProcessStartTimeUtc = DateTimeOffset.UnixEpoch,
            }));
        return request;
    }

    private static bool TryReportActivation(string workspace, bool pending = false)
    {
        if (FindRequest(workspace, "state-transfer") is not string path)
        {
            return false;
        }
        SessionStateTransferRequest request = SessionStateTransferProtocol.ReadRequest(File.ReadAllText(path));
        Assert.Equal(SessionStateTransferAction.Inspect, request.Action);
        File.WriteAllText(
            SessionLaunchProtocol.ResultPathFor(path),
            SessionStateTransferProtocol.SerializeResult(new SessionStateTransferResult
            {
                RequestId = request.RequestId,
                Pending = pending
            }));
        return true;
    }

    private static Task<MxcExecutionResult> GuestSuccess() =>
        Task.FromResult(new MxcExecutionResult(0, string.Empty, string.Empty));
}

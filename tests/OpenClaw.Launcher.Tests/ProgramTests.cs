using System.IO.Compression;
using OpenClaw.Launcher.Mxc;
using OpenClaw.Launcher.Gateway;
using OpenClaw.Launcher.Session;
using OpenClaw.Launcher.Tests.Gateway;
using OpenClaw.Launcher.Tests.Session;
using OpenClaw.SessionProtocol;
using System.Text.Json;

namespace OpenClaw.Launcher.Tests;

public sealed class ProgramTests : IDisposable
{
    private readonly string _testDirectory = TestDirectory.Create();
    private FakeMxcSessionClient? _lastSessionBackend;
    private bool? _interactiveLogon = true;

    [Fact]
    public async Task AgentForwardsEveryArgumentIntoTheSession()
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        HostOptions setupOptions = CreateSetupOptions(applicationDirectory);
        SessionRuntime runtime = CreateSessionRuntime();
        int setupExitCode = await Program.RunControlAsync(
            setupOptions,
            ["setup"],
            _ => { },
            TextWriter.Null,
            TextWriter.Null,
            installationLifecycle: new FailingFreshLifecycle(runtime) { TeardownSucceeds = true });
        Assert.Equal(0, setupExitCode);

        string[] arguments = ["gateway", "run", "--port", "12345", "--", "a b"];
        string[]? forwarded = null;
        _lastSessionBackend!.AttachedBehavior = _ =>
        {
            string requestPath = Directory.GetFiles(
                _lastSessionBackend.Metadata!.EphemeralWorkspacePath,
                "launch-*.json").Single();
            SessionLaunchRequest request = SessionLaunchProtocol.ReadRequest(
                File.ReadAllText(requestPath));
            forwarded = [.. request.Arguments!.Skip(1)];
            File.WriteAllText(
                SessionLaunchProtocol.ResultPathFor(requestPath),
                SessionLaunchProtocol.SerializeResult(new SessionLaunchResult
                {
                    RequestId = request.RequestId,
                    Launched = true,
                    ExitCode = 7,
                }));
            return Task.FromResult(0);
        };
        _lastSessionBackend.ExecuteBehavior = _ =>
        {
            string requestPath = Directory.GetFiles(
                _lastSessionBackend.Metadata!.EphemeralWorkspacePath,
                "config-readiness-*.json").Single();
            SessionConfigReadinessRequest request =
                SessionConfigReadinessProtocol.ReadRequest(
                    File.ReadAllText(requestPath));
            File.WriteAllText(
                SessionLaunchProtocol.ResultPathFor(requestPath),
                SessionConfigReadinessProtocol.SerializeResult(
                    new SessionConfigReadinessResult
                    {
                        RequestId = request.RequestId,
                        State = SessionConfigReadinessState.StartupEligible,
                        Reason = SessionConfigReadinessReason.GatewayModeLocal
                    }));
            return Task.FromResult(new MxcExecutionResult(0, string.Empty, string.Empty));
        };
        var error = new StringWriter();

        int exitCode = await Program.RunAgentAsync(
            new HostOptions(
                applicationDirectory,
                setupOptions.PackagedNodeArchivePath,
                arguments),
            _ => { },
            _ => runtime,
            probeReadiness: SupportedHost,
            getPackageFamilyName: () => runtime.Paths.PackageFamilyName,
            readEnvironmentVariable: _ => null,
            isInteractive: () => true,
            error: error,
            getLogonSessionId: () => "logon-a");

        Assert.Equal(arguments, forwarded);
        Assert.Equal(7, exitCode);
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact]
    public async Task SuccessfulInteractiveAgentStartsAnEligibleGatewayThatWasNeverStarted()
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        HostOptions setupOptions = CreateSetupOptions(applicationDirectory);
        SessionRuntime runtime = CreateSessionRuntime();
        int setupExitCode = await Program.RunControlAsync(
            setupOptions,
            ["setup"],
            _ => { },
            TextWriter.Null,
            TextWriter.Null,
            installationLifecycle: new FailingFreshLifecycle(runtime) { TeardownSucceeds = true });
        Assert.Equal(0, setupExitCode);

        _lastSessionBackend!.AttachedBehavior = _ =>
        {
            string requestPath = Directory.GetFiles(
                _lastSessionBackend.Metadata!.EphemeralWorkspacePath,
                "launch-*.json").Single();
            SessionLaunchRequest request = SessionLaunchProtocol.ReadRequest(
                File.ReadAllText(requestPath));
            File.WriteAllText(
                SessionLaunchProtocol.ResultPathFor(requestPath),
                SessionLaunchProtocol.SerializeResult(new SessionLaunchResult
                {
                    RequestId = request.RequestId,
                    Launched = true,
                    ExitCode = 0,
                }));
            return Task.FromResult(0);
        };
        _lastSessionBackend.ExecuteBehavior = _ =>
        {
            string[] readinessRequests = Directory.GetFiles(
                _lastSessionBackend.Metadata!.EphemeralWorkspacePath,
                "config-readiness-*.json");
            if (readinessRequests.Length == 0)
            {
                // Everything after readiness is the gateway launch. Failing it
                // here proves the launcher tried to start the gateway and that
                // the failure cannot reach the user's exit code.
                return Task.FromResult(new MxcExecutionResult(1, string.Empty, "launch refused"));
            }

            SessionConfigReadinessRequest request =
                SessionConfigReadinessProtocol.ReadRequest(
                    File.ReadAllText(readinessRequests.Single()));
            File.WriteAllText(
                SessionLaunchProtocol.ResultPathFor(readinessRequests.Single()),
                SessionConfigReadinessProtocol.SerializeResult(
                    new SessionConfigReadinessResult
                    {
                        RequestId = request.RequestId,
                        State = SessionConfigReadinessState.StartupEligible,
                        Reason = SessionConfigReadinessReason.GatewayModeLocal
                    }));
            return Task.FromResult(new MxcExecutionResult(0, string.Empty, string.Empty));
        };
        var error = new StringWriter();

        int exitCode = await Program.RunAgentAsync(
            new HostOptions(
                applicationDirectory,
                setupOptions.PackagedNodeArchivePath,
                ["status"]),
            _ => { },
            _ => runtime,
            probeReadiness: SupportedHost,
            getPackageFamilyName: () => runtime.Paths.PackageFamilyName,
            readEnvironmentVariable: _ => null,
            isInteractive: () => true,
            error: error,
            getLogonSessionId: () => "logon-a",
            errorIsProcessConsoleWriter: () => true,
            errorIsInteractive: () => false,
            supportsUnicode: () => true);

        // The launcher now finishes the job instead of telling the user to run
        // the start command themselves.
        Assert.NotNull(runtime.GatewayState.Read().Record);
        Assert.DoesNotContain(
            AgentGatewayGuidance.Hint,
            error.ToString(),
            StringComparison.Ordinal);

        // A postflight convenience must never turn a successful OpenClaw
        // command into a failure.
        Assert.Equal(0, exitCode);
        // A missing launch acknowledgement is not proof of failure.
        Assert.Contains(
            "clawctl gateway-service status",
            error.ToString(),
            StringComparison.Ordinal);

        // Leaving it unacknowledged is what makes a later run retry.
        Assert.False(
            new GatewayGuidanceStateStore(runtime.Paths.GatewayGuidanceStatePath)
                .IsAcknowledged("logon-a"));
    }

    [Fact]
    public async Task SuppressedAutoStartStillRendersTheHintWithColorAndUnicode()
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        HostOptions setupOptions = CreateSetupOptions(applicationDirectory);
        SessionRuntime runtime = CreateSessionRuntime();
        int setupExitCode = await Program.RunControlAsync(
            setupOptions,
            ["setup"],
            _ => { },
            TextWriter.Null,
            TextWriter.Null,
            installationLifecycle: new FailingFreshLifecycle(runtime) { TeardownSucceeds = true });
        Assert.Equal(0, setupExitCode);

        _lastSessionBackend!.AttachedBehavior = _ =>
        {
            string requestPath = Directory.GetFiles(
                _lastSessionBackend.Metadata!.EphemeralWorkspacePath,
                "launch-*.json").Single();
            SessionLaunchRequest request = SessionLaunchProtocol.ReadRequest(
                File.ReadAllText(requestPath));
            File.WriteAllText(
                SessionLaunchProtocol.ResultPathFor(requestPath),
                SessionLaunchProtocol.SerializeResult(new SessionLaunchResult
                {
                    RequestId = request.RequestId,
                    Launched = true,
                    ExitCode = 0,
                }));
            return Task.FromResult(0);
        };
        ConfigureConfigReadiness(
            _lastSessionBackend,
            SessionConfigReadinessState.StartupEligible,
            SessionConfigReadinessReason.GatewayModeLocal);
        var error = new StringWriter();

        int exitCode = await Program.RunAgentAsync(
            new HostOptions(
                applicationDirectory,
                setupOptions.PackagedNodeArchivePath,
                ["status"]),
            _ => { },
            _ => runtime,
            probeReadiness: SupportedHost,
            getPackageFamilyName: () => runtime.Paths.PackageFamilyName,
            readEnvironmentVariable: name =>
                name == OpenClawRuntimeEnvironment.AutoGatewayStartVariable ? "0" : null,
            isInteractive: () => true,
            error: error,
            getLogonSessionId: () => "logon-a",
            errorIsProcessConsoleWriter: () => true,
            errorIsInteractive: () => false,
            supportsUnicode: () => true);

        Assert.Equal(0, exitCode);
        // Opting out restores the previous experience exactly, including the
        // crab identity and the accent palette on an ANSI-capable stderr.
        Assert.Null(runtime.GatewayState.Read().Record);
        Assert.Contains("\u001b[", error.ToString(), StringComparison.Ordinal);
        Assert.Contains("\U0001f980", error.ToString(), StringComparison.Ordinal);
        Assert.Contains(
            AgentGatewayGuidance.Hint,
            System.Text.RegularExpressions.Regex.Replace(
                error.ToString(),
                "\u001b\\[[0-9;]*m",
                string.Empty),
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(17)]
    public async Task BackendAdvisoryFailurePreservesAgentExitCode(int childExitCode)
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        HostOptions setupOptions = CreateSetupOptions(applicationDirectory);
        SessionRuntime runtime = CreateSessionRuntime();
        int setupExitCode = await Program.RunControlAsync(
            setupOptions,
            ["setup"],
            _ => { },
            TextWriter.Null,
            TextWriter.Null,
            installationLifecycle: new FailingFreshLifecycle(runtime) { TeardownSucceeds = true });
        Assert.Equal(0, setupExitCode);

        FakeMxcSessionClient backend = _lastSessionBackend!;
        backend.AttachedBehavior = _ =>
        {
            string requestPath = Directory.GetFiles(
                backend.Metadata!.EphemeralWorkspacePath,
                "launch-*.json").Single();
            SessionLaunchRequest request = SessionLaunchProtocol.ReadRequest(
                File.ReadAllText(requestPath));
            File.WriteAllText(
                SessionLaunchProtocol.ResultPathFor(requestPath),
                SessionLaunchProtocol.SerializeResult(new SessionLaunchResult
                {
                    RequestId = request.RequestId,
                    Launched = true,
                    ExitCode = childExitCode,
                }));
            backend.ExecuteFailure =
                new MxcException(MxcErrorCode.BackendError, "readiness dispatch failed");
            return Task.FromResult(0);
        };
        var log = new List<string>();

        int exitCode = await Program.RunAgentAsync(
            new HostOptions(
                applicationDirectory,
                setupOptions.PackagedNodeArchivePath,
                ["status"]),
            log.Add,
            _ => runtime,
            probeReadiness: SupportedHost,
            getPackageFamilyName: () => runtime.Paths.PackageFamilyName,
            readEnvironmentVariable: _ => null,
            isInteractive: () => true,
            error: TextWriter.Null,
            getLogonSessionId: () => "logon-advisory");

        Assert.Equal(childExitCode, exitCode);
        Assert.Contains(
            log,
            line => line.Contains(
                "MxcException: readiness dispatch failed",
                StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("start", "Preparing the isolated session.")]
    [InlineData("restart", "Preparing to restart the gateway.")]
    public async Task GatewayLifecycleNarratesOnStandardErrorOnly(
        string action,
        string firstStage)
    {
        SessionRuntime runtime = await SetUpSessionAsync().ConfigureAwait(true);
        ((FakeMxcSessionClient)runtime.Backend).ExecuteFailure =
            new SessionException("gateway launch failed");
        using var output = new StringWriter();
        using var error = new StringWriter();

        Assert.Equal(1, await Program.RunControlAsync(
                CreateSetupOptions(Path.Combine(_testDirectory, "app")),
                ["gateway-service", action],
                _ => { },
                output,
                error,
                installationLifecycle: new FailingFreshLifecycle(runtime),
                getLogonSessionId: () => $"logon-{action}"));

        Assert.Contains(firstStage, error.ToString(), StringComparison.Ordinal);
        Assert.Contains("could not be confirmed", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(firstStage, output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ManualGatewayStartAcknowledgesBeforeAStartFailure()
    {
        SessionRuntime runtime = await SetUpSessionAsync().ConfigureAwait(true);
        ((FakeMxcSessionClient)runtime.Backend).ExecuteFailure =
            new SessionException("gateway start failed");

        Assert.Equal(1, await Program.RunControlAsync(
                CreateSetupOptions(Path.Combine(_testDirectory, "app")),
                ["gateway-service", "start"],
                _ => { },
                TextWriter.Null,
                TextWriter.Null,
                installationLifecycle: new FailingFreshLifecycle(runtime),
                getLogonSessionId: () => "logon-manual"));

        var store = new GatewayGuidanceStateStore(
            runtime.Paths.GatewayGuidanceStatePath);
        Assert.True(store.IsAcknowledged("logon-manual"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task StatusJsonKeepsAnAcceptedLaunchStartingAndConfigEligibilitySeparate(
        bool gatewayOnly,
        bool startupEligible)
    {
        SessionRuntime runtime = await SetUpSessionAsync();
        var backend = (FakeMxcSessionClient)runtime.Backend;
        var clock = new Gateway.AdvancingTimeProvider(DateTimeOffset.UtcNow);
        new GatewayConfigurationStore(runtime.Paths.GatewayConfigurationPath).Write(
            new GatewayLaunchConfiguration { Port = 18789 });
        ConfigureGatewayLaunch(backend, new SessionInspectResult
        {
            ProcessFound = true,
            StartTimeMatches = true,
            SupervisorState = SessionSupervisorStatus.RunningState
        }, startupEligible ? SessionConfigReadinessState.StartupEligible : SessionConfigReadinessState.NotReady);
        var lifecycle = new StubbedRecoveryLifecycle(runtime);
        HostOptions options = CreateSetupOptions(Path.Combine(_testDirectory, "app"));
        Assert.Equal(0, await Program.RunControlAsync(
            options,
            ["gateway-service", "start", "--json"],
            _ => { },
            TextWriter.Null,
            TextWriter.Null,
            installationLifecycle: lifecycle,
            clock: clock,
            getLogonSessionId: () => "logon-pending"));
        string recorded = await File.ReadAllTextAsync(runtime.Paths.GatewayStatePath);
        backend.Calls.Clear();
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            options,
            gatewayOnly ? ["gateway-service", "status", "--json"] : ["status", "--json"],
            _ => { },
            output,
            error,
            installationLifecycle: lifecycle);

        Assert.Equal(0, exitCode);
        Assert.Empty(error.ToString());
        using JsonDocument document = JsonDocument.Parse(output.ToString());
        JsonElement root = document.RootElement;
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        JsonElement gateway = root.GetProperty("gateway");
        Assert.Equal("starting", gateway.GetProperty("state").GetString());
        Assert.Equal(
            startupEligible ? "startup-eligible" : "not-ready",
            gateway.GetProperty("readiness").GetProperty("state").GetString());
        Assert.False(gateway.TryGetProperty("ownership", out _));
        Assert.False(gateway.TryGetProperty("url", out _));
        Assert.False(gateway.TryGetProperty("port", out _));
        Assert.False(root.TryGetProperty("error", out _));
        Assert.Equal(recorded, await File.ReadAllTextAsync(runtime.Paths.GatewayStatePath));
        Assert.DoesNotContain(backend.Calls, call =>
            call.StartsWith("provision", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CorrelatedGatewayCommandsKeepTheReceiptAndRefuseUnownedCleanup()
    {
        const string attempt = "1234567890abcdef1234567890abcdef";
        const string other = "abcdef1234567890abcdef1234567890";
        SessionRuntime runtime = await SetUpSessionAsync();
        var backend = (FakeMxcSessionClient)runtime.Backend;
        var clock = new Gateway.AdvancingTimeProvider(DateTimeOffset.UtcNow);
        var lifecycle = new StubbedRecoveryLifecycle(runtime);
        HostOptions options = CreateSetupOptions(Path.Combine(_testDirectory, "app"));
        ConfigureGatewayLaunch(backend, new SessionInspectResult
        {
            ProcessFound = true,
            StartTimeMatches = true,
            SupervisorState = SessionSupervisorStatus.RunningState
        });

        async Task<(int ExitCode, JsonDocument Document)> Run(params string[] arguments)
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            int exit = await Program.RunControlAsync(options, arguments, _ => { }, output, error,
                installationLifecycle: lifecycle, clock: clock, getLogonSessionId: () => "fixture").ConfigureAwait(true);
            Assert.Empty(error.ToString());
            return (exit, JsonDocument.Parse(output.ToString()));
        }

        (int createdExit, JsonDocument created) = await Run("gateway-service", "start", "--attempt-id", attempt, "--json");
        using (created)
        {
            Assert.Equal(0, createdExit);
            Assert.Equal(attempt, created.RootElement.GetProperty("gateway").GetProperty("launch").GetProperty("attemptId").GetString());
            Assert.Equal("created", created.RootElement.GetProperty("gateway").GetProperty("launch").GetProperty("disposition").GetString());
        }
        (int adoptedExit, JsonDocument adopted) = await Run("gateway-service", "start", "--attempt-id", other, "--json");
        using (adopted)
        {
            Assert.Equal(0, adoptedExit);
            Assert.Equal(attempt, adopted.RootElement.GetProperty("gateway").GetProperty("launch").GetProperty("attemptId").GetString());
            Assert.Equal("adopted", adopted.RootElement.GetProperty("gateway").GetProperty("launch").GetProperty("disposition").GetString());
        }
        int executions = backend.ExecutedCommandLines.Count;
        (int mismatchExit, JsonDocument mismatch) = await Run("gateway-service", "stop", "--if-attempt-id", other, "--json");
        using (mismatch)
        {
            Assert.Equal(1, mismatchExit);
            Assert.Equal(executions, backend.ExecutedCommandLines.Count);
            Assert.Equal("launch_ownership_refused", mismatch.RootElement.GetProperty("error").GetProperty("type").GetString());
            Assert.Equal("attempt-mismatch", mismatch.RootElement.GetProperty("gateway").GetProperty("launch").GetProperty("refusal").GetString());
        }
        ConfigureGatewayLaunch(backend, new SessionInspectResult { Error = "fixture inspection unavailable" });
        (int unknownExit, JsonDocument unknown) = await Run("gateway-service", "status", "--json");
        using (unknown)
        {
            Assert.Equal(1, unknownExit);
            Assert.Equal("unknown", unknown.RootElement.GetProperty("gateway").GetProperty("state").GetString());
            Assert.Equal(attempt, unknown.RootElement.GetProperty("gateway").GetProperty("launch").GetProperty("attemptId").GetString());
            Assert.Equal(1, unknown.RootElement.GetProperty("integration").GetProperty("gatewayLaunch").GetProperty("version").GetInt32());
        }
        (int refusedExit, JsonDocument refused) = await Run("gateway-service", "stop", "--if-attempt-id", attempt, "--json");
        using (refused)
        {
            Assert.Equal(1, refusedExit);
            Assert.Equal("ownership-unverified", refused.RootElement.GetProperty("gateway").GetProperty("launch").GetProperty("refusal").GetString());
        }
        ConfigureGatewayLaunch(backend, new SessionInspectResult
        {
            ProcessFound = true,
            StartTimeMatches = true
        });
        var inspectBehavior = backend.ExecuteBehavior!;
        backend.ExecuteBehavior = request => request.CommandLine.Contains("--stop", StringComparison.Ordinal)
            ? throw new IOException("Fixture stop acknowledgement lost.")
            : inspectBehavior(request);
        string retained = await File.ReadAllTextAsync(runtime.Paths.GatewayStatePath);
        (int lostStopExit, JsonDocument lostStop) = await Run("gateway-service", "stop", "--if-attempt-id", attempt, "--json");
        using (lostStop)
        {
            Assert.Equal(1, lostStopExit);
            Assert.Equal("launch_ownership_refused", lostStop.RootElement.GetProperty("error").GetProperty("type").GetString());
            Assert.Equal(attempt, lostStop.RootElement.GetProperty("gateway").GetProperty("launch").GetProperty("attemptId").GetString());
            Assert.Equal("ownership-unverified", lostStop.RootElement.GetProperty("gateway").GetProperty("launch").GetProperty("refusal").GetString());
            Assert.Equal(retained, await File.ReadAllTextAsync(runtime.Paths.GatewayStatePath));
        }
        ConfigureGatewayLaunch(backend, new SessionInspectResult());
        (int stoppedExit, JsonDocument stopped) = await Run("gateway-service", "stop", "--if-attempt-id", attempt, "--json");
        using (stopped)
        {
            Assert.Equal(0, stoppedExit);
            Assert.Equal("not-running", stopped.RootElement.GetProperty("gateway").GetProperty("launch").GetProperty("stopOutcome").GetString());
        }
    }

    [Theory]
    [InlineData("io")]
    [InlineData("mxc")]
    [InlineData("session")]
    public async Task GatewayStartDispatchFailureKeepsItsCorrelatedJsonReceipt(string failure)
    {
        const string attempt = "1234567890abcdef1234567890abcdef";
        SessionRuntime runtime = await SetUpSessionAsync();
        ((FakeMxcSessionClient)runtime.Backend).ExecuteFailure = failure switch
        {
            "io" => new IOException("Fixture acknowledgement lost."),
            "mxc" => new MxcException(MxcErrorCode.BackendError, "Fixture acknowledgement lost."),
            _ => new SessionException("Fixture acknowledgement lost.")
        };
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            CreateSetupOptions(Path.Combine(_testDirectory, "app")),
            ["gateway-service", "start", "--attempt-id", attempt, "--json"],
            _ => { }, output, error,
            installationLifecycle: new StubbedRecoveryLifecycle(runtime),
            getLogonSessionId: () => "fixture");

        Assert.Equal(1, exitCode);
        Assert.Empty(error.ToString());
        using JsonDocument document = JsonDocument.Parse(output.ToString());
        JsonElement gateway = document.RootElement.GetProperty("gateway");
        Assert.Equal("unknown", gateway.GetProperty("state").GetString());
        Assert.Equal(attempt, gateway.GetProperty("launch").GetProperty("attemptId").GetString());
        Assert.Equal("created", gateway.GetProperty("launch").GetProperty("disposition").GetString());
        Assert.True(runtime.GatewayState.Read().Record!.LaunchPending);
        Assert.Equal(attempt, runtime.GatewayState.Read().Record!.AttemptId);
    }

    [Theory]
    [InlineData("start", false)]
    [InlineData("start", true)]
    [InlineData("restart", false)]
    [InlineData("restart", true)]
    public async Task GatewayStartAcknowledgesAnOwnedPendingLaunchWithoutClaimingReadiness(
        string action,
        bool json)
    {
        SessionRuntime runtime = await SetUpSessionAsync();
        var clock = new Gateway.AdvancingTimeProvider(DateTimeOffset.UtcNow);
        new GatewayConfigurationStore(runtime.Paths.GatewayConfigurationPath).Write(
            new GatewayLaunchConfiguration { Port = 18789 });
        ConfigureGatewayLaunch((FakeMxcSessionClient)runtime.Backend, new SessionInspectResult
        {
            ProcessFound = true,
            StartTimeMatches = true,
            SupervisorState = SessionSupervisorStatus.RunningState
        });
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            CreateSetupOptions(Path.Combine(_testDirectory, "app")),
            json ? ["gateway-service", action, "--json"] : ["gateway-service", action, "--no-color"],
            _ => { },
            output,
            error,
            installationLifecycle: new StubbedRecoveryLifecycle(runtime),
            clock: clock,
            getLogonSessionId: () => "logon-pending");

        Assert.Equal(0, exitCode);
        Assert.True(clock.WaitCount > 0);
        GatewayRecord record = runtime.GatewayState.Read().Record!;
        Assert.Equal(1234, record.ProcessId);
        Assert.Equal(18789, record.Port);
        Assert.False(record.LaunchPending);
        Assert.Null(record.ObservedPorts);
        if (json)
        {
            using JsonDocument document = JsonDocument.Parse(output.ToString());
            JsonElement root = document.RootElement;
            Assert.True(root.GetProperty("ok").GetBoolean());
            Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
            Assert.Equal($"gateway-service {action}", root.GetProperty("command").GetString());
            Assert.Equal("isolated-session", root.GetProperty("integration").GetProperty("kind").GetString());
            Assert.Equal(1, root.GetProperty("integration").GetProperty("version").GetInt32());
            JsonElement gateway = root.GetProperty("gateway");
            Assert.Equal("starting", gateway.GetProperty("state").GetString());
            Assert.False(gateway.TryGetProperty("ownership", out _));
            Assert.False(gateway.TryGetProperty("url", out _));
            Assert.False(gateway.TryGetProperty("port", out _));
            Assert.False(gateway.TryGetProperty("readiness", out _));
            Assert.False(root.TryGetProperty("companion", out _));
            Assert.False(root.TryGetProperty("error", out _));
            Assert.Equal(string.Empty, error.ToString());
        }
        else
        {
            Assert.Contains("starting", output.ToString(), StringComparison.Ordinal);
            Assert.Contains("not listening yet", output.ToString(), StringComparison.Ordinal);
            Assert.Contains("gateway-service status", output.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("Open Control UI", output.ToString(), StringComparison.Ordinal);
            Assert.Contains("Waiting for the gateway", error.ToString(), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("start", false)]
    [InlineData("start", true)]
    [InlineData("restart", false)]
    [InlineData("restart", true)]
    public async Task GatewayStartDoesNotAcknowledgeAnExitedOrUnobservableLaunch(
        string action,
        bool inspectionFailed)
    {
        SessionRuntime runtime = await SetUpSessionAsync();
        ConfigureGatewayLaunch((FakeMxcSessionClient)runtime.Backend, new SessionInspectResult
        {
            ProcessFound = true,
            StartTimeMatches = true,
            SupervisorState = inspectionFailed ? null : SessionSupervisorStatus.ExitedState,
            SupervisorDetail = inspectionFailed ? null : "the application exited with code 78",
            Error = inspectionFailed ? "inspection failed" : null
        });
        using var output = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            CreateSetupOptions(Path.Combine(_testDirectory, "app")),
            ["gateway-service", action, "--json"],
            _ => { },
            output,
            TextWriter.Null,
            installationLifecycle: new StubbedRecoveryLifecycle(runtime),
            getLogonSessionId: () => "logon-failed");

        Assert.Equal(1, exitCode);
        using JsonDocument document = JsonDocument.Parse(output.ToString());
        JsonElement root = document.RootElement;
        Assert.False(root.GetProperty("ok").GetBoolean());
        Assert.Equal(inspectionFailed ? "unknown" : "stopped",
            root.GetProperty("gateway").GetProperty("state").GetString());
        Assert.Equal("created",
            root.GetProperty("gateway").GetProperty("launch").GetProperty("disposition").GetString());
        Assert.Contains(
            inspectionFailed ? "inspection failed" : "exited with code 78",
            root.GetProperty("error").GetProperty("message").GetString(),
            StringComparison.Ordinal);
        Assert.NotNull(runtime.GatewayState.Read().Record);
    }

    [Fact]
    public async Task ManualGatewayRestartAcknowledgesBeforeAStartFailure()
    {
        SessionRuntime runtime = await SetUpSessionAsync().ConfigureAwait(true);
        ((FakeMxcSessionClient)runtime.Backend).ExecuteFailure =
            new SessionException("gateway restart failed");

        Assert.Equal(1, await Program.RunControlAsync(
                CreateSetupOptions(Path.Combine(_testDirectory, "app")),
                ["gateway-service", "restart"],
                _ => { },
                TextWriter.Null,
                TextWriter.Null,
                installationLifecycle: new FailingFreshLifecycle(runtime),
                getLogonSessionId: () => "logon-restart"));

        var store = new GatewayGuidanceStateStore(
            runtime.Paths.GatewayGuidanceStatePath);
        Assert.True(store.IsAcknowledged("logon-restart"));
    }

    [Fact]
    public async Task RetainedRecoveryScriptUpgradesWithoutManualAcknowledgement()
    {
        SessionRuntime runtime = await SetUpSessionAsync().ConfigureAwait(true);
        string activationScriptPath =
            Path.ChangeExtension(runtime.Paths.GatewayLauncherPath, ".ps1");
        string legacyScript =
            GatewayLauncherScript.CreateLegacyActivationScript(
                runtime.Paths.PackageFamilyName!,
                "gateway-service start");
        await File.WriteAllTextAsync(
            activationScriptPath,
            legacyScript,
            CancellationToken.None);
        ((FakeMxcSessionClient)runtime.Backend).ExecuteFailure =
            new SessionException("gateway recovery failed");

        Assert.Equal(1, await Program.RunControlAsync(
                CreateSetupOptions(Path.Combine(_testDirectory, "app")),
                ["gateway-service", "start"],
                _ => { },
                TextWriter.Null,
                TextWriter.Null,
                installationLifecycle: new FailingFreshLifecycle(runtime),
                getLogonSessionId: () => "logon-recovery"));

        var store = new GatewayGuidanceStateStore(
            runtime.Paths.GatewayGuidanceStatePath);
        Assert.False(store.IsAcknowledged("logon-recovery"));
        Assert.Contains(
            GatewayLauncherScript.ControlArguments,
            await File.ReadAllTextAsync(
                activationScriptPath,
                CancellationToken.None),
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task RecoveryRemediationMigratesLegacyFilesAndPreservesSessionData(
        bool fallback,
        bool scriptHostGeneration)
    {
        SessionRuntime runtime = await SetUpSessionAsync();
        SessionRecord recorded = runtime.RequireSetup();
        string workspace = recorded.WorkspacePath!;
        var configuration = new GatewayConfigurationStore(runtime.Paths.GatewayConfigurationPath);
        configuration.Write(new GatewayLaunchConfiguration
        {
            Port = ushort.MaxValue,
            WorkingDirectory = workspace
        });
        byte[] configurationBefore = await File.ReadAllBytesAsync(runtime.Paths.GatewayConfigurationPath);
        string dataPath = Path.Combine(workspace, "retained %PATH% 日本語.json");
        await File.WriteAllTextAsync(dataPath, "{\"fixture\":\"retained session data\"}");
        byte[] dataBefore = await File.ReadAllBytesAsync(dataPath);
        string helperPath = Path.Combine(_testDirectory, "WindowsApps", "openclaw-gateway-recovery.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(helperPath)!);
        await File.WriteAllTextAsync(helperPath, "fixture alias");
        string startupFolder = Path.Combine(_testDirectory, "startup");
        Directory.CreateDirectory(startupFolder);
        var scheduler = new Gateway.FakeGatewayTaskScheduler();
        var recovery = new GatewayPersistenceManager(
            scheduler,
            new GatewayPersistenceOptions(
                UserSid: "S-1-5-21-1",
                PackageFamilyName: runtime.Paths.PackageFamilyName!,
                HelperPath: helperPath,
                LegacyLauncherPath: runtime.Paths.GatewayLauncherPath,
                StartupFolderPath: startupFolder,
                StateDirectory: runtime.Paths.StateRoot,
                StartupLinks: new Gateway.FakeStartupLinkStore()));
        string legacyLauncher = scriptHostGeneration
            ? runtime.Paths.GatewayLauncherPath
            : Path.ChangeExtension(runtime.Paths.GatewayLauncherPath, ".cmd");
        string legacyFallback = Path.ChangeExtension(
            recovery.FallbackPath,
            scriptHostGeneration ? ".wsf" : ".cmd");
        string marker = scriptHostGeneration
            ? GatewayLauncherScript.ScriptHostMarker
            : GatewayLauncherScript.Marker;
        await File.WriteAllTextAsync(legacyLauncher, marker);
        await File.WriteAllTextAsync(legacyFallback, marker);
        await File.WriteAllTextAsync(
            Path.ChangeExtension(runtime.Paths.GatewayLauncherPath, ".ps1"),
            GatewayLauncherScript.CreateLegacyActivationScript(
                runtime.Paths.PackageFamilyName!, "gateway-service start"));
        if (fallback)
        {
            scheduler.RegisterResult = GatewayTaskOperation.Failure("Access is denied.");
        }
        else
        {
            scheduler.Probe = GatewayTaskProbe.Present(GatewayTaskDefinition.CreateSnapshot(
                "S-1-5-21-1", helperPath) with
            {
                Command = scriptHostGeneration
                    ? @"C:\Windows\System32\wscript.exe"
                    : @"C:\Windows\System32\cmd.exe",
                Arguments = scriptHostGeneration
                    ? $"//B //Nologo \"{legacyLauncher}\""
                    : $"/d /c \"\"{legacyLauncher}\"\""
            });
        }
        GatewayPersistenceStatus before = await recovery.GetStatusAsync(CancellationToken.None);
        Assert.Equal(GatewayPersistenceState.ActionRequired, before.State);
        Assert.StartsWith("clawctl ", before.Remediation, StringComparison.Ordinal);
        string[] arguments = [.. before.Remediation!.Split(' ').Skip(1), "--json"];
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            CreateSetupOptions(Path.Combine(_testDirectory, "app")),
            arguments,
            _ => { },
            output,
            error,
            installationLifecycle: new StubbedRecoveryLifecycle(runtime, recovery));

        Assert.True(exitCode == 0, $"'{before.Remediation}' returned {exitCode}: {error}");
        using JsonDocument document = JsonDocument.Parse(output.ToString());
        Assert.True(document.RootElement.GetProperty("ok").GetBoolean());
        SessionRecord retained = runtime.RequireSetup();
        Assert.Equal(recorded.SandboxId, retained.SandboxId);
        Assert.Equal(recorded.Generation, retained.Generation);
        Assert.Equal(recorded.AgentUserSid, retained.AgentUserSid);
        Assert.Equal(recorded.WorkspacePath, retained.WorkspacePath);
        Assert.Equal(configurationBefore, await File.ReadAllBytesAsync(runtime.Paths.GatewayConfigurationPath));
        Assert.Equal(dataBefore, await File.ReadAllBytesAsync(dataPath));
        GatewayPersistenceStatus after = await recovery.GetStatusAsync(CancellationToken.None);
        Assert.Equal(GatewayPersistenceState.Ready, after.State);
        Assert.Equal(fallback ? GatewayPersistenceLane.StartupFolderFallback : GatewayPersistenceLane.TaskScheduler,
            after.Lane);
        Assert.False(File.Exists(legacyLauncher));
        Assert.False(File.Exists(legacyFallback));
        Assert.False(File.Exists(Path.ChangeExtension(runtime.Paths.GatewayLauncherPath, ".ps1")));
        Assert.Equal(fallback, File.Exists(recovery.FallbackPath));
    }

    /// <summary>
    /// The preload travels on Node's argument vector so OpenClaw's reconstructed
    /// agent CLI retains it without replacing the agent's <c>NODE_OPTIONS</c>.
    /// </summary>
    [Fact]
    public async Task AgentLaunchNamesTheNativeRedirectWithoutSettingNodeOptions()
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        HostOptions setupOptions = CreateSetupOptions(applicationDirectory);
        SessionRuntime runtime = CreateSessionRuntime();
        int setupExitCode = await Program.RunControlAsync(
            setupOptions,
            ["setup"],
            _ => { },
            TextWriter.Null,
            TextWriter.Null,
            installationLifecycle: new FailingFreshLifecycle(runtime) { TeardownSucceeds = true });
        Assert.Equal(0, setupExitCode);

        // Stands in for a setup that staged native packages.
        string nativeRoot = Path.Combine(_testDirectory, "agent-native", "0123456789abcdef");
        Directory.CreateDirectory(nativeRoot);
        SetupRecord staged = runtime.SetupState.Read(runtime.ApplicationId).Record!;
        runtime.SetupState.Write(staged with { AgentNativeRoot = nativeRoot });

        SessionLaunchRequest? launched = null;
        _lastSessionBackend!.AttachedBehavior = _ =>
        {
            string requestPath = Directory.GetFiles(
                _lastSessionBackend.Metadata!.EphemeralWorkspacePath,
                "launch-*.json").Single();
            SessionLaunchRequest request = SessionLaunchProtocol.ReadRequest(
                File.ReadAllText(requestPath));
            launched = request;

            File.WriteAllText(
                SessionLaunchProtocol.ResultPathFor(requestPath),
                SessionLaunchProtocol.SerializeResult(new SessionLaunchResult
                {
                    RequestId = request.RequestId,
                    Launched = true,
                    ExitCode = 0,
                }));
            return Task.FromResult(0);
        };

        await Program.RunAgentAsync(
            new HostOptions(
                applicationDirectory,
                setupOptions.PackagedNodeArchivePath,
                ["doctor"]),
            _ => { },
            _ => runtime,
            probeReadiness: SupportedHost,
            getPackageFamilyName: () => runtime.Paths.PackageFamilyName,
            readEnvironmentVariable: name =>
                name == OpenClawRuntimeEnvironment.NodeOptionsVariable
                    ? "--host-only-flag"
                    : null).ConfigureAwait(true);

        Assert.NotNull(launched);
        Assert.Equal("--import", launched.Arguments![0]);
        Assert.Contains(
            OpenClawRuntimeEnvironment.NativeRedirectFileName,
            launched.Arguments[1],
            StringComparison.Ordinal);
        Assert.Equal(
            Path.Combine(applicationDirectory, "openclaw.mjs"),
            launched.Arguments[2]);
        Assert.Equal("doctor", launched.Arguments[3]);
        Assert.Null(launched.NodeOptionsSuffix);
        Assert.Equal(nativeRoot, launched.NativeRootPath);

        // The assigned environment must not carry NODE_OPTIONS at all: it
        // would replace the agent's, and the host's value is not the agent's.
        Assert.False(
            launched.Environment!.ContainsKey(
                OpenClawRuntimeEnvironment.NodeOptionsVariable));
    }

    [Fact]
    public async Task AgentControlCExitsSilentlyWithPortableInterruptedCode()
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        HostOptions setupOptions = CreateSetupOptions(applicationDirectory);
        SessionRuntime runtime = CreateSessionRuntime();
        int setupExitCode = await Program.RunControlAsync(
            setupOptions,
            ["setup"],
            _ => { },
            TextWriter.Null,
            TextWriter.Null,
            installationLifecycle: new FailingFreshLifecycle(runtime) { TeardownSucceeds = true });
        Assert.Equal(0, setupExitCode);
        _lastSessionBackend!.AttachedBehavior = _ =>
            Task.FromResult(unchecked((int)0xc000013a));

        int exitCode = await Program.RunAgentAsync(
            new HostOptions(applicationDirectory, setupOptions.PackagedNodeArchivePath, ["status"]),
            _ => { },
            _ => runtime,
            probeReadiness: SupportedHost,
            getPackageFamilyName: () => runtime.Paths.PackageFamilyName,
            readEnvironmentVariable: _ => null);

        Assert.Equal(130, exitCode);
    }

    [Fact]
    public async Task PowerShellLaunchUsesTheNativeAwareShimAndMapsControlC()
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        HostOptions options = CreateSetupOptions(applicationDirectory);
        SessionRuntime runtime = CreateSessionRuntime();
        var lifecycle = new FailingFreshLifecycle(runtime) { TeardownSucceeds = true };
        int setupExitCode = await Program.RunControlAsync(
            options,
            ["setup"],
            _ => { },
            TextWriter.Null,
            TextWriter.Null,
            installationLifecycle: lifecycle);
        Assert.Equal(0, setupExitCode);
        string nativeRoot = Path.Combine(_testDirectory, "agent-native", "0123456789abcdef");
        Directory.CreateDirectory(nativeRoot);
        SetupRecord staged = runtime.SetupState.Read(runtime.ApplicationId).Record!;
        runtime.SetupState.Write(staged with { AgentNativeRoot = nativeRoot });
        _lastSessionBackend!.ExecuteBehavior = _ =>
        {
            string requestPath = Directory.GetFiles(
                _lastSessionBackend.Metadata!.EphemeralWorkspacePath,
                "tools-*.json").Single();
            SessionToolInstallRequest request = SessionRuntimeProtocol.ReadToolInstallRequest(
                File.ReadAllText(requestPath));
            File.WriteAllText(
                SessionLaunchProtocol.ResultPathFor(requestPath),
                SessionRuntimeProtocol.SerializeToolInstallResult(new SessionToolInstallResult
                {
                    RequestId = request.RequestId,
                    ShimPath = @"C:\Users\agent\Shared\.openclaw-tools\openclaw.cmd"
                }));
            return Task.FromResult(new MxcExecutionResult(0, string.Empty, string.Empty));
        };
        SessionLaunchRequest? launched = null;
        _lastSessionBackend!.AttachedBehavior = _ =>
        {
            string requestPath = Directory.GetFiles(
                _lastSessionBackend.Metadata!.EphemeralWorkspacePath,
                "launch-*.json").Single();
            launched = SessionLaunchProtocol.ReadRequest(File.ReadAllText(requestPath));
            return Task.FromResult(unchecked((int)0xc000013a));
        };
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            options,
            ["pwsh"],
            _ => { },
            output,
            error,
            installationLifecycle: lifecycle);

        Assert.Equal(130, exitCode);
        Assert.Equal(string.Empty, output.ToString());
        Assert.Equal(string.Empty, error.ToString());
        Assert.NotNull(launched);
        Assert.Equal(nativeRoot, launched.NativeRootPath);
        Assert.Null(launched.NodeOptionsSuffix);
        string[] pathPrefix = launched.PathPrefix!.Split(Path.PathSeparator);
        Assert.Equal(
            @"C:\Users\agent\Shared\.openclaw-tools",
            pathPrefix[0]);
        Assert.Equal(
            Path.GetDirectoryName(launched.Environment![AgentToolShim.NodeVariable]),
            pathPrefix[1]);
        Assert.False(
            launched.Environment.ContainsKey(
                OpenClawRuntimeEnvironment.NativeApplicationRootVariable));
        Assert.False(
            launched.Environment.ContainsKey(
                OpenClawRuntimeEnvironment.NativeStagedRootVariable));
        Assert.Equal(
            applicationDirectory,
            launched.Environment[AgentToolShim.NativeApplicationRootVariable]);
        Assert.Equal(
            nativeRoot,
            launched.Environment[AgentToolShim.NativeStagedRootVariable]);
        Assert.Contains(
            OpenClawRuntimeEnvironment.NativeRedirectFileName,
            launched.Environment[AgentToolShim.NativePreloadUrlVariable],
            StringComparison.Ordinal);
    }

    public static TheoryData<string[], string[]> PowerShellOneShotCases => new()
    {
        {
            ["pwsh", "--command", "Get-Content ~/foo.txt; Write-Output '%PATH%'"],
            [
                "-NoLogo",
                "-NoProfile",
                "-Command",
                "Get-Content ~/foo.txt; Write-Output '%PATH%'"
            ]
        },
        {
            [
                "pwsh",
                "--file",
                @".\scripts\diagnose.ps1",
                "--",
                "--name",
                "hello world",
                "%PATH%"
            ],
            [
                "-NoLogo",
                "-NoProfile",
                "-File",
                @".\scripts\diagnose.ps1",
                "--name",
                "hello world",
                "%PATH%"
            ]
        }
    };

    [Theory]
    [MemberData(nameof(PowerShellOneShotCases))]
    public async Task PowerShellOneShotModePreservesArgumentsAndExitCode(
        string[] commandLine,
        string[] expectedArguments)
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        HostOptions options = CreateSetupOptions(applicationDirectory);
        SessionRuntime runtime = CreateSessionRuntime();
        var lifecycle = new FailingFreshLifecycle(runtime) { TeardownSucceeds = true };
        int setupExitCode = await Program.RunControlAsync(
            options,
            ["setup"],
            _ => { },
            TextWriter.Null,
            TextWriter.Null,
            installationLifecycle: lifecycle);
        Assert.Equal(0, setupExitCode);
        Directory.CreateDirectory(Path.GetDirectoryName(runtime.Paths.CompletionCachePath)!);
        File.WriteAllText(runtime.Paths.CompletionCachePath, "cached completion");
        SessionRecord sessionRecord = new SessionStateStore(runtime.Paths.SessionStatePath)
            .Read(runtime.ApplicationId).Record!;
        _lastSessionBackend!.ExecuteBehavior = _ =>
        {
            string requestPath = Directory.GetFiles(
                _lastSessionBackend.Metadata!.EphemeralWorkspacePath,
                "tools-*.json").Single();
            SessionToolInstallRequest request = SessionRuntimeProtocol.ReadToolInstallRequest(
                File.ReadAllText(requestPath));
            File.WriteAllText(
                SessionLaunchProtocol.ResultPathFor(requestPath),
                SessionRuntimeProtocol.SerializeToolInstallResult(new SessionToolInstallResult
                {
                    RequestId = request.RequestId,
                    ShimPath = @"C:\Users\agent\Shared\.openclaw-tools\openclaw.cmd"
                }));
            return Task.FromResult(new MxcExecutionResult(0, string.Empty, string.Empty));
        };
        SessionLaunchRequest? launched = null;
        _lastSessionBackend.AttachedBehavior = _ =>
        {
            string requestPath = Directory.GetFiles(
                _lastSessionBackend.Metadata!.EphemeralWorkspacePath,
                "launch-*.json").Single();
            launched = SessionLaunchProtocol.ReadRequest(File.ReadAllText(requestPath));
            File.WriteAllText(
                SessionLaunchProtocol.ResultPathFor(requestPath),
                SessionLaunchProtocol.SerializeResult(new SessionLaunchResult
                {
                    RequestId = launched.RequestId,
                    Launched = true,
                    ExitCode = 23
                }));
            return Task.FromResult(0);
        };

        int exitCode = await Program.RunControlAsync(
            options,
            commandLine,
            _ => { },
            TextWriter.Null,
            TextWriter.Null,
            installationLifecycle: lifecycle);

        Assert.Equal(23, exitCode);
        Assert.NotNull(launched);
        Assert.Equal(expectedArguments, launched.Arguments);
        Assert.Equal(sessionRecord.WorkspacePath, launched.WorkingDirectory);
        Assert.False(File.Exists(Path.Combine(
            sessionRecord.WorkspacePath!,
            ".openclaw",
            "cache",
            "completion.ps1")));
        string[] pathPrefix = launched.PathPrefix!.Split(Path.PathSeparator);
        Assert.Equal(
            @"C:\Users\agent\Shared\.openclaw-tools",
            pathPrefix[0]);
        Assert.Equal(
            Path.GetDirectoryName(launched.Environment![AgentToolShim.NodeVariable]),
            pathPrefix[1]);
    }

    [Fact]
    public async Task AgentFailsLoudlyWhenTheMachineCannotHostASession()
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        bool runtimeCreated = false;

        SessionException failure = await Assert.ThrowsAsync<SessionException>(
            () => Program.RunAgentAsync(
                new HostOptions(applicationDirectory, null, ["--version"]),
                _ => { },
                _ =>
                {
                    runtimeCreated = true;
                    return CreateSessionRuntime();
                },
                probeReadiness: _ => Task.FromResult(new MxcReadinessReport(
                    "runtime",
                    null,
                    null,
                    MxcHostSupport.Unsupported,
                    null,
                    MxcSupportEvidence.HostBuild)),
                getPackageFamilyName: () => "OpenClaw.Gateway_test",
                readEnvironmentVariable: _ => null));

        Assert.False(runtimeCreated);
        AssertRecommendsNewerWindows(failure.Message);
    }

    [Fact]
    public async Task SetupFailsLoudlyWhenTheMachineCannotHostASession()
    {
        string applicationDirectory = Path.Combine(_testDirectory, "app");
        Directory.CreateDirectory(applicationDirectory);
        string entryPoint = Path.Combine(applicationDirectory, "openclaw.mjs");
        await File.WriteAllTextAsync(entryPoint, "console.log('fixture');");
        DateTime lastWriteTime = File.GetLastWriteTimeUtc(entryPoint);
        var options = new HostOptions(applicationDirectory, null, []);
        using var output = new StringWriter();
        using var error = new StringWriter();

        // The test host is unpackaged, so production readiness reports a
        // machine that cannot own a session.
        SessionException failure = await Assert.ThrowsAsync<SessionException>(
            () => Program.RunControlAsync(
                options,
                ["setup"],
                _ => { },
                output,
                error));

        AssertRecommendsNewerWindows(failure.Message);
        Assert.True(File.Exists(entryPoint));
        Assert.Equal(lastWriteTime, File.GetLastWriteTimeUtc(entryPoint));

        // The attempted requirement check is visible on stderr, but nothing is
        // reported as ready on a machine that cannot host a session.
        Assert.Contains(
            "Checking isolated-session support.",
            error.ToString(),
            StringComparison.Ordinal);
        Assert.Equal(string.Empty, output.ToString());
    }

    [Fact]
    public async Task SetupJsonFailureWritesOnlyTheVersionedErrorDocument()
    {
        string applicationDirectory = Path.Combine(_testDirectory, "app");
        Directory.CreateDirectory(applicationDirectory);
        await File.WriteAllTextAsync(
            Path.Combine(applicationDirectory, "openclaw.mjs"),
            "console.log('fixture');");
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            new HostOptions(applicationDirectory, null, []),
            ["setup", "--json"],
            _ => { },
            output,
            error);

        Assert.Equal(1, exitCode);
        Assert.Empty(error.ToString());
        using JsonDocument document = JsonDocument.Parse(output.ToString());
        JsonElement root = document.RootElement;
        Assert.False(root.GetProperty("ok").GetBoolean());
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("setup", root.GetProperty("command").GetString());
        Assert.Equal("cli_error", root.GetProperty("error").GetProperty("type").GetString());
    }

    [Fact]
    public async Task AgentUsesTheRuntimeInstalledForTheSessionWithoutHostFallback()
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        HostOptions options = CreateSetupOptions(applicationDirectory);
        SessionRuntime runtime = CreateSessionRuntime();
        var lifecycle = new FailingFreshLifecycle(runtime) { TeardownSucceeds = true };

        int setupExitCode = await Program.RunControlAsync(
            options,
            ["setup"],
            _ => { },
            TextWriter.Null,
            TextWriter.Null,
            installationLifecycle: lifecycle);
        Assert.Equal(0, setupExitCode);

        string expectedAgentNode = runtime.SetupState
            .Read(runtime.ApplicationId).Record!.AgentNodePath!;
        _lastSessionBackend!.AttachedBehavior = _ =>
        {
            string requestPath = Directory.GetFiles(
                _lastSessionBackend.Metadata!.EphemeralWorkspacePath,
                "launch-*.json").Single();
            SessionLaunchRequest request = SessionLaunchProtocol.ReadRequest(
                File.ReadAllText(requestPath));
            Assert.Equal(expectedAgentNode, request.Executable);
            Assert.Equal(
                _lastSessionBackend.Metadata!.EphemeralWorkspacePath,
                request.WorkingDirectory);
            Assert.Equal(
                "enabled",
                request.Environment![OpenClawRuntimeEnvironment.GatewayIsolationVariable]);
            return Task.FromResult(0);
        };

        await Assert.ThrowsAsync<SessionException>(() => Program.RunAgentAsync(
            options,
            _ => { },
            _ => runtime,
            _ => Task.FromResult(new MxcReadinessReport(
                "runtime",
                null,
                null,
                MxcHostSupport.Supported,
                null,
                MxcSupportEvidence.HostBuild)),
            () => "OpenClaw.Gateway_test",
            _ => null));
    }

    [Fact]
    public async Task UnsupportedMachineFailsBeforeTouchingSavedSessionState()
    {
        SessionRuntime runtime = CreateSessionRuntime();
        string applicationDirectory = Path.Combine(_testDirectory, "fallback-app");
        Directory.CreateDirectory(applicationDirectory);
        await File.WriteAllTextAsync(
            Path.Combine(applicationDirectory, "openclaw.mjs"),
            "fixture").ConfigureAwait(true);
        Directory.CreateDirectory(Path.GetDirectoryName(runtime.Paths.SessionStatePath)!);
        await File.WriteAllTextAsync(
            runtime.Paths.SessionStatePath,
            "{ not json").ConfigureAwait(true);

        SessionException failure = await Assert.ThrowsAsync<SessionException>(
            () => Program.RunAgentAsync(
                new HostOptions(applicationDirectory, null, ["--version"]),
                _ => { },
                _ => runtime,
                _ => Task.FromResult(new MxcReadinessReport(
                    null,
                    null,
                    "backend unavailable",
                    MxcHostSupport.Unsupported,
                    null,
                    MxcSupportEvidence.HostBuild)),
                () => runtime.Paths.PackageFamilyName,
                _ => null));

        AssertRecommendsNewerWindows(failure.Message);
    }

    [Fact]
    public async Task UnpackagedHostFailsWithoutCreatingASessionRuntime()
    {
        string applicationDirectory = Path.Combine(_testDirectory, "unpackaged-app");
        Directory.CreateDirectory(applicationDirectory);
        await File.WriteAllTextAsync(
            Path.Combine(applicationDirectory, "openclaw.mjs"),
            "fixture").ConfigureAwait(true);
        bool runtimeCreated = false;

        SessionException failure = await Assert.ThrowsAsync<SessionException>(
            () => Program.RunAgentAsync(
                new HostOptions(applicationDirectory, null, ["--version"]),
                _ => { },
                createSessionRuntime: _ =>
                {
                    runtimeCreated = true;
                    return CreateSessionRuntime();
                },
                probeReadiness: _ => Task.FromResult(new MxcReadinessReport(
                    null,
                    null,
                    "backend unavailable",
                    MxcHostSupport.Unsupported,
                    null,
                    MxcSupportEvidence.HostBuild)),
                getPackageFamilyName: () => null,
                readEnvironmentVariable: _ => null));

        Assert.False(runtimeCreated);
        Assert.Contains("installed package", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AgentRefusesForeignSessionRecord()
    {
        SessionRuntime runtime = await SetUpSessionAsync();

        SessionRecord record = new SessionStateStore(runtime.Paths.SessionStatePath)
            .Read(runtime.ApplicationId).Record!;
        new SessionStateStore(runtime.Paths.SessionStatePath).Write(record with
        {
            SandboxId = SandboxIdFor("PFN:Some.Other.App_abc123")
        });

        SessionException failure = await Assert.ThrowsAsync<SessionException>(
            () => RunAgentOnSupportedHostAsync(runtime));

        Assert.Contains("Some.Other.App", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AgentRefusesSetupSessionMismatch()
    {
        SessionRuntime runtime = await SetUpSessionAsync();
        SetupRecord setup = runtime.SetupState.Read(runtime.ApplicationId).Record!;
        runtime.SetupState.Write(setup with { SandboxId = "iso:different" });

        SessionException failure = await Assert.ThrowsAsync<SessionException>(
            () => RunAgentOnSupportedHostAsync(runtime));

        Assert.Contains("different session", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AgentRefusesUnreadableSessionRecord()
    {
        SessionRuntime runtime = await SetUpSessionAsync();
        await File.WriteAllTextAsync(runtime.Paths.SessionStatePath, "{ not json");

        SessionException failure = await Assert.ThrowsAsync<SessionException>(
            () => RunAgentOnSupportedHostAsync(runtime));

        Assert.Contains("not valid JSON", failure.Message, StringComparison.Ordinal);
        Assert.Contains("clawctl setup", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AgentSurfacesAnUnavailableSessionRuntimeInsteadOfRunningOnTheHost()
    {
        SessionRuntime runtime = await SetUpSessionAsync();
        _lastSessionBackend!.StartFailure = new MxcException(
            MxcErrorCode.RuntimeUnavailable,
            "The MXC runtime is not available.");

        SessionCapabilityUnavailableException failure =
            await Assert.ThrowsAsync<SessionCapabilityUnavailableException>(
                () => RunAgentOnSupportedHostAsync(runtime));

        Assert.Contains("not available", failure.Message, StringComparison.Ordinal);
    }

    // An SSH or remoting shell has no INTERACTIVE group, and the Windows
    // IsolationSession broker refuses its COM activation with access denied.
    // That surfaced as "This shouldn't happen" and was misread as an elevation
    // defect; the user needs to be told to use a desktop terminal instead.
    [Fact]
    public async Task NonInteractiveActivationDenialNamesTheLogonInsteadOfAnUnexpectedFailure()
    {
        SessionRuntime runtime = await SetUpSessionAsync();
        _interactiveLogon = false;
        _lastSessionBackend!.StartFailure = ActivationAccessDenied();

        InteractiveLogonRequiredException failure =
            await Assert.ThrowsAsync<InteractiveLogonRequiredException>(
                () => RunAgentOnSupportedHostAsync(runtime));

        Assert.Contains("interactive sign-in", failure.Message, StringComparison.Ordinal);
        Assert.Contains("desktop session", failure.Message, StringComparison.Ordinal);
        Assert.Same(_lastSessionBackend.StartFailure, failure.InnerException);
    }

    [Fact]
    public async Task InteractiveActivationDenialStaysAnUnexpectedCapabilityFailure()
    {
        SessionRuntime runtime = await SetUpSessionAsync();
        _lastSessionBackend!.StartFailure = ActivationAccessDenied();

        SessionCapabilityUnavailableException failure =
            await Assert.ThrowsAsync<SessionCapabilityUnavailableException>(
                () => RunAgentOnSupportedHostAsync(runtime));

        Assert.Contains("Access is denied", failure.Message, StringComparison.Ordinal);
    }

    private static MxcException ActivationAccessDenied() =>
        new(
            MxcErrorCode.RuntimeUnavailable,
            "IsolationSession runtime API activation failed: Access is denied. (native code 0x80070005)",
            "BackendUnavailable",
            operation: "IsoSessionOps.ActivateInstance",
            nativeCode: "0x80070005");

    // Issue #288: once Windows forgot the recorded agent user, status advised
    // `clawctl setup --fresh`, which clears the record naming the previous
    // agent, and `openclaw` repeated the OS's `IsoSessionCli.exe create-user`
    // advice. Plain setup followed by recover keeps that agent's state.
    [Fact]
    public async Task StaleRecordedSessionPointsAtSetupAndRecoverRatherThanAReset()
    {
        SessionRuntime runtime = await SetUpSessionAsync();
        _lastSessionBackend!.StartFailure = WindowsForgotTheAgentUser();
        using var output = new StringWriter();

        int statusExitCode = await Program.RunControlAsync(
            new HostOptions(null, null, []),
            ["status"],
            _ => { },
            output,
            TextWriter.Null,
            installationLifecycle: new FailingFreshLifecycle(runtime));
        RecordedSessionMissingException failure =
            await Assert.ThrowsAsync<RecordedSessionMissingException>(
                () => RunAgentOnSupportedHostAsync(runtime));

        string status = FlattenRenderedText(output.ToString());
        Assert.Equal(1, statusExitCode);
        Assert.Contains("Run: clawctl setup", status, StringComparison.Ordinal);
        Assert.Contains("clawctl recover", status, StringComparison.Ordinal);
        Assert.DoesNotContain("--fresh", status, StringComparison.Ordinal);
        Assert.Contains("agent agent_1", failure.Message, StringComparison.Ordinal);
        Assert.Contains("`clawctl setup`", failure.Message, StringComparison.Ordinal);
        Assert.Contains("`clawctl recover`", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("IsoSessionCli", failure.Message, StringComparison.Ordinal);
        Assert.Same(_lastSessionBackend.StartFailure, failure.InnerException);
    }

    [Fact]
    public async Task SetupThatReplacesAStaleSessionNamesThePreviousAgentForRecovery()
    {
        SessionRuntime runtime = await SetUpSessionAsync();
        _lastSessionBackend!.StartFailureForSandbox = sandboxId =>
            sandboxId.Value == "iso:sandbox1" ? WindowsForgotTheAgentUser() : null;
        List<string> log = [];
        using var output = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            new HostOptions(
                Path.Combine(_testDirectory, "app"),
                Path.Combine(_testDirectory, "node-v24.15.0-win-x64.zip"),
                []),
            ["setup"],
            log.Add,
            output,
            TextWriter.Null,
            new StubbedRecoveryLifecycle(runtime));

        string text = FlattenRenderedText(output.ToString());
        Assert.True(exitCode == 0, text);
        Assert.Equal("iso:sandbox2", runtime.Coordinator.GetRecordedStatus().Record!.SandboxId);
        Assert.Contains("Previous agent: agent_1", text, StringComparison.Ordinal);
        Assert.Contains("Run: clawctl recover", text, StringComparison.Ordinal);
        Assert.Contains(
            "Left superseded agent 'agent_1' (S-1-5-21-0-0-0-1001) in place for `clawctl recover`.",
            log);
        Assert.DoesNotContain(
            _lastSessionBackend.Calls,
            call => call.StartsWith("deprovision", StringComparison.Ordinal));
    }

    // The message and remediation Windows returned in the #288 report.
    private static MxcException WindowsForgotTheAgentUser() =>
        new(
            MxcErrorCode.StaleId,
            "The provision was not found. No provisioned agent user found for this agent " +
            "user name. Provision an agent user first with 'IsoSessionCli.exe create-user', " +
            "then retry. (native code 0x80070490)",
            "StaleId",
            operation: "IsoSessionOps.StartSessionAsync",
            nativeCode: "0x80070490",
            remediation:
                "No provisioned agent user found for this agent user name. Provision an " +
                "agent user first with 'IsoSessionCli.exe create-user', then retry.");

    [Fact]
    public async Task TeardownRequiresForceBeforeRemovingTheSession()
    {
        SessionRuntime runtime = CreateSessionRuntime();
        using var error = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            new HostOptions(null, null, []),
            ["teardown"],
            _ => { },
            TextWriter.Null,
            error,
            installationLifecycle: new FailingFreshLifecycle(runtime));

        Assert.Equal(1, exitCode);
        Assert.Contains("--force", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SetupRejectsTheRemovedNoIsolationOption()
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        var lifecycle = new FailingFreshLifecycle(CreateSessionRuntime());
        using var error = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            CreateSetupOptions(applicationDirectory),
            ["setup", "--no-isolation"],
            _ => { },
            TextWriter.Null,
            error,
            installationLifecycle: lifecycle);

        Assert.Equal(1, exitCode);
        Assert.Empty(lifecycle.Calls);
        Assert.Contains("--no-isolation", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SetupIgnoresTheRemovedSessionOptOutVariable()
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        SessionRuntime runtime = CreateSessionRuntime();
        var lifecycle = new FailingFreshLifecycle(runtime) { TeardownSucceeds = true };
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            CreateSetupOptions(applicationDirectory),
            ["setup"],
            _ => { },
            output,
            error,
            installationLifecycle: lifecycle,
            readEnvironmentVariable: name =>
                name == "OPENCLAW_SESSION" ? "0" : null);

        Assert.Equal(0, exitCode);
        Assert.NotNull(runtime.SetupState.Read(runtime.ApplicationId).Record);
        string narration = error.ToString();
        Assert.Contains("Checking isolated-session support.", narration, StringComparison.Ordinal);
        Assert.Contains("Preparing the isolated session.", narration, StringComparison.Ordinal);
        Assert.Contains(
            "Installing Node.js in the isolated session.",
            narration,
            StringComparison.Ordinal);
        Assert.Contains("Enabling gateway startup at sign-in.", narration, StringComparison.Ordinal);
        Assert.Contains("Finalizing setup.", narration, StringComparison.Ordinal);
        string result = output.ToString();
        Assert.Contains("openclaw onboard", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Checking isolated-session support.", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Finalizing setup.", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Ready")]
    [InlineData("Preparing")]
    [InlineData("TearingDown")]
    [InlineData("Unreadable")]
    [InlineData("ForeignIdentity")]
    [InlineData("UnsupportedSchema")]
    public async Task SetupPreservesSurvivingEvidenceWhenTheSessionRecordIsMissing(string state)
    {
        SessionRuntime runtime = await SetUpSessionAsync().ConfigureAwait(true);
        File.Delete(runtime.Paths.SessionStatePath);
        SetupRecord marker = runtime.SetupState.Read(runtime.ApplicationId).Record!;
        if (Enum.TryParse(state, out SetupPhase phase))
        {
            runtime.SetupState.Write(marker with { Phase = phase });
        }
        else if (state == "ForeignIdentity")
        {
            runtime.SetupState.Write(marker with { ApplicationId = "PFN:SomeoneElse_test" });
        }
        else
        {
            await File.WriteAllTextAsync(
                runtime.Paths.SetupStatePath,
                state == "Unreadable" ? "{ not json" : """{"schemaVersion":999}""")
                .ConfigureAwait(true);
        }

        byte[] evidence = await File.ReadAllBytesAsync(runtime.Paths.SetupStatePath).ConfigureAwait(true);
        var backend = (FakeMxcSessionClient)runtime.Backend;
        backend.Calls.Clear();
        using var output = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            CreateSetupOptions(Path.Combine(_testDirectory, "app")),
            ["setup", "--json"],
            _ => { },
            output,
            output,
            installationLifecycle: new FailingFreshLifecycle(runtime)).ConfigureAwait(true);

        Assert.Equal(1, exitCode);
        Assert.Empty(backend.Calls);
        Assert.Equal(evidence, await File.ReadAllBytesAsync(runtime.Paths.SetupStatePath).ConfigureAwait(true));
        Assert.Equal(SessionStateFault.Missing, runtime.Coordinator.GetRecordedStatus().Fault);
        using JsonDocument result = JsonDocument.Parse(output.ToString());
        string error = result.RootElement.GetProperty("error").GetProperty("message").GetString()!;
        Assert.Contains("setup evidence remains", error, StringComparison.Ordinal);
        Assert.Contains("clawctl setup --fresh --force", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FreshSetupWithMissingOwnershipRequiresForceAndRetainsResidualLocator(bool force)
    {
        SessionRuntime runtime = await SetUpSessionAsync().ConfigureAwait(true);
        string oldSandboxId = runtime.SetupState.Read(runtime.ApplicationId).Record!.SandboxId!;
        File.Delete(runtime.Paths.SessionStatePath);
        byte[] evidence = await File.ReadAllBytesAsync(runtime.Paths.SetupStatePath).ConfigureAwait(true);
        var backend = (FakeMxcSessionClient)runtime.Backend;
        backend.Calls.Clear();
        var scheduler = new Gateway.FakeGatewayTaskScheduler();
        var lifecycle = new FailingFreshLifecycle(runtime)
        {
            Teardown = CreateTeardownOrchestrator(runtime, _ => { }, scheduler),
            StateCleaner = new InstallationStateCleaner(
                runtime.Paths,
                Path.Combine(_testDirectory, "product-state"))
        };
        using var output = new StringWriter();
        var logs = new List<string>();

        int exitCode = await Program.RunControlAsync(
            CreateSetupOptions(Path.Combine(_testDirectory, "app")),
            force ? ["setup", "--fresh", "--force"] : ["setup", "--fresh"],
            logs.Add,
            output,
            output,
            installationLifecycle: lifecycle).ConfigureAwait(true);

        Assert.Empty(scheduler.Calls);
        Assert.DoesNotContain(backend.Calls, call => call.Contains(oldSandboxId, StringComparison.Ordinal));
        string report = await File.ReadAllTextAsync(runtime.Paths.PreResetReportPath).ConfigureAwait(true);
        Assert.Contains($"setupSandboxId={oldSandboxId}", report, StringComparison.Ordinal);
        Assert.Contains("sessionRecordFault=Missing", report, StringComparison.Ordinal);
        if (force)
        {
            Assert.Equal(0, exitCode);
            Assert.NotEqual(oldSandboxId, runtime.SetupState.Read(runtime.ApplicationId).Record!.SandboxId);
            Assert.Contains("provision", backend.Calls);
            Assert.Contains("could not confirm external cleanup", output.ToString(), StringComparison.Ordinal);
            Assert.Contains(logs, line => line.Contains("did not prove a pristine machine", StringComparison.Ordinal));
        }
        else
        {
            Assert.Equal(1, exitCode);
            Assert.Empty(backend.Calls);
            Assert.Equal(evidence, await File.ReadAllBytesAsync(runtime.Paths.SetupStatePath).ConfigureAwait(true));
            Assert.DoesNotContain("clean", lifecycle.Calls);
        }
    }

    [Fact]
    public async Task SetupRetriesAfterProvisioningFailedBeforeASessionWasRecorded()
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        SessionRuntime runtime = await FailSetupDuringProvisioningAsync(applicationDirectory)
            .ConfigureAwait(true);

        int exitCode = await Program.RunControlAsync(
            CreateSetupOptions(applicationDirectory),
            ["setup"],
            _ => { },
            TextWriter.Null,
            TextWriter.Null,
            installationLifecycle: new FailingFreshLifecycle(runtime)).ConfigureAwait(true);

        Assert.Equal(0, exitCode);
        SetupRecord marker = runtime.SetupState.Read(runtime.ApplicationId).Record!;
        Assert.Equal(SetupPhase.Ready, marker.Phase);
        Assert.Equal(runtime.Coordinator.GetRecordedStatus().Record!.SandboxId, marker.SandboxId);
    }

    [Fact]
    public async Task TeardownClearsSetupThatFailedBeforeRecordingASession()
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        SessionRuntime runtime = await FailSetupDuringProvisioningAsync(applicationDirectory)
            .ConfigureAwait(true);
        var backend = (FakeMxcSessionClient)runtime.Backend;
        backend.Calls.Clear();
        TeardownOrchestrator orchestrator = CreateTeardownOrchestrator(
            runtime,
            _ => { },
            new Gateway.FakeGatewayTaskScheduler());

        TeardownResult result = await orchestrator.RunAsync(
            runtime.HelperPath,
            force: true,
            CancellationToken.None).ConfigureAwait(true);

        Assert.True(result.Succeeded);
        Assert.False(result.SessionRemoved);
        Assert.Equal(SetupStateFault.Missing, runtime.SetupState.Read(runtime.ApplicationId).Fault);
        Assert.Empty(backend.Calls);
    }

    [Fact]
    public async Task OpenNamesSurvivingSetupEvidenceWhenTheSessionRecordIsMissing()
    {
        SessionRuntime runtime = await SetUpSessionAsync().ConfigureAwait(true);
        File.Delete(runtime.Paths.SessionStatePath);
        var backend = (FakeMxcSessionClient)runtime.Backend;
        backend.Calls.Clear();
        using var output = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            new HostOptions(null, null, []),
            ["open"],
            _ => { },
            output,
            TextWriter.Null,
            installationLifecycle: new FailingFreshLifecycle(runtime),
            launchBrowserAsync: _ => Task.CompletedTask).ConfigureAwait(true);

        string text = FlattenRenderedText(output.ToString());
        Assert.Equal(1, exitCode);
        Assert.Contains("setup evidence remains", text, StringComparison.Ordinal);
        Assert.Contains("clawctl setup --fresh --force", text, StringComparison.Ordinal);
        Assert.DoesNotContain("No session has been recorded", text, StringComparison.Ordinal);
        Assert.Empty(backend.Calls);
    }

    [Fact]
    public async Task StatusNamesSurvivingSetupEvidenceInsteadOfSuggestingSetup()
    {
        SessionRuntime runtime = await SetUpSessionAsync().ConfigureAwait(true);
        File.Delete(runtime.Paths.SessionStatePath);
        using var output = new StringWriter();

        await Program.RunControlAsync(
            new HostOptions(null, null, []),
            ["status"],
            _ => { },
            output,
            TextWriter.Null,
            installationLifecycle: new FailingFreshLifecycle(runtime)).ConfigureAwait(true);

        string text = FlattenRenderedText(output.ToString());
        Assert.Contains("setup evidence remains", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Run:", text, StringComparison.Ordinal);
    }

    // Setup writes its Preparing marker before provisioning, so a provisioning
    // failure leaves that marker with neither a sandbox ID nor a session record.
    private async Task<SessionRuntime> FailSetupDuringProvisioningAsync(string applicationDirectory)
    {
        SessionRuntime runtime = CreateSessionRuntime();
        var backend = (FakeMxcSessionClient)runtime.Backend;
        backend.ProvisionFailure = new MxcException(MxcErrorCode.BackendError, "provisioning failed");

        _ = await Assert.ThrowsAsync<MxcException>(() => Program.RunControlAsync(
            CreateSetupOptions(applicationDirectory),
            ["setup"],
            _ => { },
            TextWriter.Null,
            TextWriter.Null,
            installationLifecycle: new FailingFreshLifecycle(runtime))).ConfigureAwait(true);

        backend.ProvisionFailure = null;
        SetupRecord marker = runtime.SetupState.Read(runtime.ApplicationId).Record!;
        Assert.Equal(SetupPhase.Preparing, marker.Phase);
        Assert.Null(marker.SandboxId);
        Assert.Equal(SessionStateFault.Missing, runtime.Coordinator.GetRecordedStatus().Fault);
        return runtime;
    }

    [Fact]
    public async Task FreshSetupStopsBeforeClearingStateWhenTeardownFails()
    {
        string applicationDirectory = Path.Combine(_testDirectory, "app");
        Directory.CreateDirectory(applicationDirectory);
        await File.WriteAllTextAsync(Path.Combine(applicationDirectory, "openclaw.mjs"), "fixture");
        var lifecycle = new FailingFreshLifecycle(CreateSessionRuntime());
        using var output = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            CreateSetupOptions(applicationDirectory),
            ["setup", "--fresh"],
            _ => { },
            output,
            TextWriter.Null,
            installationLifecycle: lifecycle);

        Assert.Equal(1, exitCode);
        Assert.Equal(["validate", "lock", "recovery", "gateway", "session"], lifecycle.Calls);
        Assert.False(lifecycle.Cleaner.Cleared);
        Assert.Contains("Session:", output.ToString(), StringComparison.Ordinal);
        Assert.Contains(
            "recovery removal failed",
            output.ToString(),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FreshSetupResetsInOrderBeforeProvisioningAndRecordsConsistentNewState()
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        SessionRuntime runtime = CreateSessionRuntime();
        var lifecycle = new FailingFreshLifecycle(runtime) { TeardownSucceeds = true };
        using var output = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            CreateSetupOptions(applicationDirectory),
            ["setup", "--fresh"],
            _ => { },
            output,
            TextWriter.Null,
            installationLifecycle: lifecycle);

        Assert.True(exitCode == 0, output.ToString());
        Assert.Equal(
            ["validate", "lock", "recovery", "gateway", "session", "clean"],
            lifecycle.Calls);
        Assert.Equal(SetupPhase.Ready, runtime.SetupState.Read(runtime.ApplicationId).Record!.Phase);
        Assert.NotNull(runtime.Coordinator.GetRecordedStatus().Record);
        Assert.Contains(
            ((FakeMxcSessionClient)runtime.Backend).Calls,
            call => call.StartsWith("execute:", StringComparison.Ordinal));
        Assert.DoesNotContain(
            ((FakeMxcSessionClient)runtime.Backend).Calls,
            call => call.StartsWith("execute-attached:", StringComparison.Ordinal));
        Assert.Contains("Session:", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("ready", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task StatusBeforeSetupOmitsAgentAndSharedFolder()
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        using var output = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            CreateSetupOptions(applicationDirectory),
            ["status"],
            _ => { },
            output,
            TextWriter.Null,
            installationLifecycle: new FailingFreshLifecycle(CreateSessionRuntime()));

        Assert.Equal(0, exitCode);
        string status = output.ToString();
        Assert.DoesNotContain("Agent:", status, StringComparison.Ordinal);
        Assert.DoesNotContain("Shared folder:", status, StringComparison.Ordinal);
        Assert.Contains("clawctl setup", status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StatusReportsSessionRuntimeGatewayAndRecovery()
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        SessionRuntime runtime = CreateSessionRuntime();
        var lifecycle = new FailingFreshLifecycle(runtime);
        using var setupOutput = new StringWriter();
        int setupExitCode = await Program.RunControlAsync(
            CreateSetupOptions(applicationDirectory),
            ["setup"],
            _ => { },
            setupOutput,
            TextWriter.Null,
            installationLifecycle: lifecycle);
        ConfigureConfigReadiness(
            (FakeMxcSessionClient)runtime.Backend,
            SessionConfigReadinessState.StartupEligible,
            SessionConfigReadinessReason.GatewayModeLocal);
        using var statusOutput = new StringWriter();

        int statusExitCode = await Program.RunControlAsync(
            CreateSetupOptions(applicationDirectory),
            ["status"],
            _ => { },
            statusOutput,
            statusOutput,
            installationLifecycle: lifecycle);

        Assert.Equal(0, setupExitCode);
        Assert.Equal(0, statusExitCode);
        string status = statusOutput.ToString();
        Assert.True(
            status.IndexOf(
                "Checking session, gateway, and recovery status.",
                StringComparison.Ordinal) <
            status.IndexOf("clawctl status", StringComparison.Ordinal));
        Assert.Contains("Session:", status, StringComparison.Ordinal);
        Assert.Contains("Agent:", status, StringComparison.Ordinal);
        Assert.Contains("agent_1", status, StringComparison.Ordinal);
        Assert.Contains("Shared folder:", status, StringComparison.Ordinal);
        Assert.Contains("Runtime:", status, StringComparison.Ordinal);
        Assert.Contains("Node.js 24.20.0", status, StringComparison.Ordinal);
        Assert.Contains("Gateway:", status, StringComparison.Ordinal);
        Assert.Contains("not started", status, StringComparison.Ordinal);
        Assert.Contains("Readiness:", status, StringComparison.Ordinal);
        Assert.Contains("startup eligible", status, StringComparison.Ordinal);
        Assert.Contains("Recovery:", status, StringComparison.Ordinal);
        Assert.Contains("configured", status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StatusJsonReportsStructuredSessionGatewayAndRecovery()
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        SessionRuntime runtime = CreateSessionRuntime();
        var lifecycle = new FailingFreshLifecycle(runtime);
        using var setupOutput = new StringWriter();
        int setupExitCode = await Program.RunControlAsync(
            CreateSetupOptions(applicationDirectory),
            ["setup"],
            _ => { },
            setupOutput,
            TextWriter.Null,
            installationLifecycle: lifecycle);
        ConfigureConfigReadiness(
            (FakeMxcSessionClient)runtime.Backend,
            SessionConfigReadinessState.StartupEligible,
            SessionConfigReadinessReason.GatewayModeLocal);
        using var statusOutput = new StringWriter();
        using var statusError = new StringWriter();

        int statusExitCode = await Program.RunControlAsync(
            CreateSetupOptions(applicationDirectory),
            ["status", "--json"],
            _ => { },
            statusOutput,
            statusError,
            installationLifecycle: lifecycle);

        Assert.Equal(0, setupExitCode);
        Assert.Equal(0, statusExitCode);
        Assert.Empty(statusError.ToString());
        using JsonDocument document = JsonDocument.Parse(statusOutput.ToString());
        JsonElement root = document.RootElement;
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("running", root.GetProperty("session").GetProperty("state").GetString());
        Assert.Equal("24.20.0", root.GetProperty("session").GetProperty("nodeVersion").GetString());
        Assert.Equal("agent_1", root.GetProperty("session").GetProperty("agentUser").GetString());
        Assert.Equal(
            ((FakeMxcSessionClient)runtime.Backend).Metadata!.EphemeralWorkspacePath,
            root.GetProperty("session").GetProperty("sharedFolder").GetString());
        Assert.Equal("not-started", root.GetProperty("gateway").GetProperty("state").GetString());
        JsonElement readiness =
            root.GetProperty("gateway").GetProperty("readiness");
        Assert.Equal("startup-eligible", readiness.GetProperty("state").GetString());
        Assert.Equal("gateway-mode-local", readiness.GetProperty("reason").GetString());
        Assert.Equal("configured", root.GetProperty("recovery").GetProperty("state").GetString());
    }

    [Fact]
    public async Task GatewayStatusStartsOnlyTheRecordedSessionAndReportsReadiness()
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        SessionRuntime runtime = CreateSessionRuntime();
        var lifecycle = new FailingFreshLifecycle(runtime);
        int setupExitCode = await Program.RunControlAsync(
            CreateSetupOptions(applicationDirectory),
            ["setup"],
            _ => { },
            TextWriter.Null,
            TextWriter.Null,
            installationLifecycle: lifecycle);
        var backend = (FakeMxcSessionClient)runtime.Backend;
        ConfigureConfigReadiness(
            backend,
            SessionConfigReadinessState.NotReady,
            SessionConfigReadinessReason.GatewayModeMissing);
        backend.Calls.Clear();
        using var output = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            CreateSetupOptions(applicationDirectory),
            ["gateway-service", "status"],
            _ => { },
            output,
            TextWriter.Null,
            installationLifecycle: lifecycle);

        Assert.Equal(0, setupExitCode);
        Assert.Equal(0, exitCode);
        Assert.Contains(
            backend.Calls,
            call => call.StartsWith("start:", StringComparison.Ordinal));
        Assert.Contains(
            backend.Calls,
            call => call.StartsWith("execute:", StringComparison.Ordinal));
        Assert.DoesNotContain(
            backend.Calls,
            call => call.StartsWith("provision", StringComparison.Ordinal));
        Assert.Contains("Readiness:", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("not ready", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("gateway.mode is missing", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(
            "clawctl gateway-service start",
            output.ToString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task GatewayStatusWithoutARecordedSessionReportsUnavailableWithoutProvisioning()
    {
        SessionRuntime runtime = CreateSessionRuntime();
        var lifecycle = new FailingFreshLifecycle(runtime);
        var backend = (FakeMxcSessionClient)runtime.Backend;
        using var output = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            CreateSetupOptions(Path.Combine(_testDirectory, "app")),
            ["gateway-service", "status"],
            _ => { },
            output,
            TextWriter.Null,
            installationLifecycle: lifecycle);

        Assert.Equal(0, exitCode);
        Assert.Empty(backend.Calls);
        Assert.Contains("Readiness:", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("unavailable", output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task StatusReportsPendingOrUnavailableActivationWithoutClaimingConfigReadiness(
        bool json,
        bool unavailable,
        bool gatewayOnly)
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        SessionRuntime runtime = CreateSessionRuntime();
        var lifecycle = new FailingFreshLifecycle(runtime);
        Assert.Equal(0, await Program.RunControlAsync(
            CreateSetupOptions(applicationDirectory), ["setup"], _ => { },
            TextWriter.Null, TextWriter.Null, installationLifecycle: lifecycle));
        var backend = (FakeMxcSessionClient)runtime.Backend;
        backend.ExecuteBehavior = _ =>
        {
            string requestPath = Directory.GetFiles(
                backend.Metadata!.EphemeralWorkspacePath, "state-transfer-*.json").Single();
            SessionStateTransferRequest request = SessionStateTransferProtocol.ReadRequest(File.ReadAllText(requestPath));
            Assert.Equal(SessionStateTransferAction.Inspect, request.Action);
            if (unavailable)
            {
                return Task.FromException<MxcExecutionResult>(
                    new MxcException(MxcErrorCode.BackendError, "state inspection unavailable"));
            }
            File.WriteAllText(SessionLaunchProtocol.ResultPathFor(requestPath),
                SessionStateTransferProtocol.SerializeResult(new SessionStateTransferResult
                {
                    RequestId = request.RequestId,
                    Pending = true,
                    TransactionId = Guid.NewGuid().ToString("N"),
                    ProfileDirectory = @"C:\Users\agent_1",
                    Phase = "activating"
                }));
            return Task.FromResult(new MxcExecutionResult(0, "", ""));
        };
        using var output = new StringWriter();
        string[] arguments = gatewayOnly ? ["gateway-service", "status"] : ["status"];
        if (json)
        {
            arguments = [.. arguments, "--json"];
        }

        int exit = await Program.RunControlAsync(
            CreateSetupOptions(applicationDirectory), arguments,
            _ => { }, output, TextWriter.Null, installationLifecycle: lifecycle);

        Assert.Equal(1, exit);
        if (json)
        {
            using JsonDocument result = JsonDocument.Parse(output.ToString());
            Assert.False(result.RootElement.GetProperty("ok").GetBoolean());
            JsonElement transfer = result.RootElement.GetProperty("stateTransfer");
            Assert.True(transfer.GetProperty("pending").GetBoolean());
            Assert.Equal(unavailable ? "unavailable" : "activating", transfer.GetProperty("phase").GetString());
            Assert.False(result.RootElement.GetProperty("gateway").TryGetProperty("readiness", out _));
        }
        else
        {
            Assert.Contains(unavailable ? "unavailable" : "activating", output.ToString(), StringComparison.Ordinal);
            Assert.Contains("restore --rollback", output.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("startup eligible", output.ToString(), StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task StatusJsonRetainsGatewayWhenReadinessProbeFails(
        bool gatewayOnly,
        bool malformedResult)
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        SessionRuntime runtime = CreateSessionRuntime();
        var lifecycle = new FailingFreshLifecycle(runtime);
        int setupExitCode = await Program.RunControlAsync(
            CreateSetupOptions(applicationDirectory),
            ["setup"],
            _ => { },
            TextWriter.Null,
            TextWriter.Null,
            installationLifecycle: lifecycle);
        var backend = (FakeMxcSessionClient)runtime.Backend;
        if (malformedResult)
        {
            backend.ExecuteBehavior = _ =>
            {
                if (WriteStateInspectionResult(backend))
                {
                    return Task.FromResult(new MxcExecutionResult(0, string.Empty, string.Empty));
                }
                string requestPath = Directory.GetFiles(
                    backend.Metadata!.EphemeralWorkspacePath,
                    "config-readiness-*.json").Single();
                File.WriteAllText(
                    SessionLaunchProtocol.ResultPathFor(requestPath),
                    SessionConfigReadinessProtocol.SerializeResult(
                        new SessionConfigReadinessResult
                        {
                            RequestId = "different-request",
                            State = SessionConfigReadinessState.StartupEligible,
                            Reason = SessionConfigReadinessReason.GatewayModeLocal
                        }));
                return Task.FromResult(
                    new MxcExecutionResult(0, string.Empty, string.Empty));
            };
        }
        else
        {
            backend.ExecuteBehavior = _ => WriteStateInspectionResult(backend)
                ? Task.FromResult(new MxcExecutionResult(0, string.Empty, string.Empty))
                : Task.FromException<MxcExecutionResult>(new MxcException(
                    MxcErrorCode.BackendError, "readiness backend unavailable"));
        }
        using var output = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            CreateSetupOptions(applicationDirectory),
            gatewayOnly
                ? ["gateway-service", "status", "--json"]
                : ["status", "--json"],
            _ => { },
            output,
            TextWriter.Null,
            installationLifecycle: lifecycle);

        Assert.Equal(0, setupExitCode);
        Assert.Equal(1, exitCode);
        using JsonDocument document = JsonDocument.Parse(output.ToString());
        JsonElement root = document.RootElement;
        Assert.False(root.GetProperty("ok").GetBoolean());
        Assert.Equal(
            "not-started",
            root.GetProperty("gateway").GetProperty("state").GetString());
        JsonElement readiness =
            root.GetProperty("gateway").GetProperty("readiness");
        Assert.Equal("unknown", readiness.GetProperty("state").GetString());
        Assert.Contains(
            malformedResult
                ? "does not match"
                : "readiness backend unavailable",
            readiness.GetProperty("detail").GetString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task GatewayStatusReportsUnknownReadinessWhenRecordedSessionIsUnavailable()
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        SessionRuntime runtime = CreateSessionRuntime();
        var lifecycle = new FailingFreshLifecycle(runtime);
        int setupExitCode = await Program.RunControlAsync(
            CreateSetupOptions(applicationDirectory),
            ["setup"],
            _ => { },
            TextWriter.Null,
            TextWriter.Null,
            installationLifecycle: lifecycle);
        ((FakeMxcSessionClient)runtime.Backend).StartFailure = new MxcException(
            MxcErrorCode.RuntimeUnavailable,
            "MXC is unavailable");
        using var output = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            CreateSetupOptions(applicationDirectory),
            ["gateway-service", "status", "--json"],
            _ => { },
            output,
            TextWriter.Null,
            installationLifecycle: lifecycle);

        Assert.Equal(0, setupExitCode);
        Assert.Equal(1, exitCode);
        using JsonDocument document = JsonDocument.Parse(output.ToString());
        JsonElement readiness = document.RootElement
            .GetProperty("gateway")
            .GetProperty("readiness");
        Assert.Equal("unknown", readiness.GetProperty("state").GetString());
        Assert.Contains(
            "MXC is unavailable",
            readiness.GetProperty("detail").GetString(),
            StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(51789, 51789)]
    [InlineData(51700, null)]
    public async Task GatewayStatusAttestsEveryOwnedListenerAndReportsOnlyAnObservedPinnedPort(
        int? pinnedPort, int? expectedPort)
    {
        // A second listener in the gateway process, such as the MCP App sandbox host or
        // the Codex plugin's loopback inference proxy on an OS-assigned port (#260),
        // leaves the endpoint ambiguous. Status still attests both listeners, and
        // reports the launch-pinned port only when it is one of them.
        SessionRuntime runtime = await SetUpSessionAsync();
        SessionRecord session = runtime.RequireSetup();
        var backend = (FakeMxcSessionClient)runtime.Backend;
        DateTimeOffset started = DateTimeOffset.UtcNow;
        runtime.GatewayState.Write(new GatewayRecord
        {
            SandboxId = session.SandboxId,
            ProcessId = 42,
            ProcessStartTimeUtc = started,
            HelperPath = runtime.HelperPath,
            Port = pinnedPort,
            ObservedPorts = [51789],
        });
        SessionOwnedListener[] owned =
        [
            new() { Port = 51789, ProcessId = 43, ProcessStartTimeUtc = started, SequenceNumber = 77 },
            new() { Port = 52535, ProcessId = 43, ProcessStartTimeUtc = started, SequenceNumber = 77 },
        ];
        backend.ExecuteBehavior = _ =>
        {
            if (!WriteStateInspectionResult(backend))
            {
                string requestPath = Directory.GetFiles(
                    backend.Metadata!.EphemeralWorkspacePath, "inspect-*.json").Single();
                SessionInspectRequest request = SessionInspectProtocol.ReadRequest(
                    File.ReadAllText(requestPath));
                File.WriteAllText(
                    SessionLaunchProtocol.ResultPathFor(requestPath),
                    SessionInspectProtocol.SerializeResult(new SessionInspectResult
                    {
                        RequestId = request.RequestId,
                        ProcessFound = true,
                        StartTimeMatches = true,
                        PortListening = true,
                        ListeningPorts = [51789, 52535],
                        ListenerOwned = true,
                        OwnedListeners = owned,
                    }));
            }
            return Task.FromResult(new MxcExecutionResult(0, string.Empty, string.Empty));
        };
        using var output = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            CreateSetupOptions(Path.Combine(_testDirectory, "app")),
            ["gateway-service", "status", "--json"],
            _ => { },
            output,
            TextWriter.Null,
            installationLifecycle: new StubbedRecoveryLifecycle(runtime));

        Assert.Equal(0, exitCode);
        using JsonDocument document = JsonDocument.Parse(output.ToString());
        JsonElement gateway = document.RootElement.GetProperty("gateway");
        Assert.Equal("running", gateway.GetProperty("state").GetString());
        Assert.Equal(
            expectedPort,
            gateway.TryGetProperty("port", out JsonElement port) ? port.GetInt32() : null);
        JsonElement ownership = gateway.GetProperty("ownership");
        Assert.Equal(session.SandboxId, ownership.GetProperty("sandboxId").GetString());
        Assert.Equal(session.AgentUserSid, ownership.GetProperty("agentUserSid").GetString());
        Assert.Equal(
            [51789, 52535],
            ownership.GetProperty("listeners").EnumerateArray()
                .Select(listener => listener.GetProperty("port").GetInt32()));
    }

    [Fact]
    public void StatusJsonFailureRetainsStateDetails()
    {
        using var output = new StringWriter();
        var result = new StatusCommandResult(
            new SessionStatus(
                SessionAvailability.Stale,
                null,
                SessionStateFault.Missing,
                "The recorded session is missing."),
            new GatewayStatusReport(
                GatewayState.Unhealthy,
                null,
                "The gateway is unhealthy."),
            new GatewayPersistenceStatus(
                GatewayPersistenceState.ActionRequired,
                GatewayPersistenceLane.TaskScheduler,
                "Recovery needs attention."),
            null);

        ClawCtlJson.WriteResult(output, result);

        using JsonDocument document = JsonDocument.Parse(output.ToString());
        JsonElement root = document.RootElement;
        Assert.False(root.GetProperty("ok").GetBoolean());
        Assert.Equal("stale", root.GetProperty("session").GetProperty("state").GetString());
        Assert.Equal("unhealthy", root.GetProperty("gateway").GetProperty("state").GetString());
        Assert.Equal(
            "action-required",
            root.GetProperty("recovery").GetProperty("state").GetString());
        Assert.Equal("cli_error", root.GetProperty("error").GetProperty("type").GetString());
        Assert.False(root.GetProperty("session").TryGetProperty("agentUser", out _));
        Assert.False(root.GetProperty("session").TryGetProperty("sharedFolder", out _));
    }

    [Fact]
    public async Task TeardownJsonWithoutForceWritesAFailureDocument()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            new HostOptions(null, null, []),
            ["teardown", "--json"],
            _ => { },
            output,
            error,
            installationLifecycle: new FailingFreshLifecycle(CreateSessionRuntime()));

        Assert.Equal(1, exitCode);
        Assert.Empty(error.ToString());
        using JsonDocument document = JsonDocument.Parse(output.ToString());
        JsonElement root = document.RootElement;
        Assert.False(root.GetProperty("ok").GetBoolean());
        Assert.Equal("teardown", root.GetProperty("command").GetString());
        Assert.Contains(
            "--force",
            root.GetProperty("error").GetProperty("message").GetString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task FreshSetupCleanerFailurePreventsProvisionAndReady()
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        var lifecycle = new FailingFreshLifecycle(CreateSessionRuntime())
        {
            TeardownSucceeds = true,
            CleanerException = new IOException("state file is locked")
        };
        using var output = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            CreateSetupOptions(applicationDirectory),
            ["setup", "--fresh"], _ => { }, output, TextWriter.Null, installationLifecycle: lifecycle);

        Assert.Equal(1, exitCode);
        Assert.Equal(["validate", "lock", "recovery", "gateway", "session", "clean"], lifecycle.Calls);
        Assert.DoesNotContain(
            "OpenClaw isolated session is ready.",
            output.ToString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task ForcedFreshSetupContinuesAfterUnresolvedOwnedCleanupAndKeepsTheWarning()
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        SessionRuntime runtime = CreateSessionRuntime();
        var lifecycle = new FailingFreshLifecycle(runtime)
        {
            TeardownResult = new TeardownResult(
                Succeeded: false,
                Message: "MXC backend is unavailable.",
                Detail: "The owned sandbox record could not be verified.")
        };
        List<string> diagnostics = [];
        using var output = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            CreateSetupOptions(applicationDirectory),
            ["setup", "--fresh", "--force"],
            diagnostics.Add,
            output,
            TextWriter.Null,
            installationLifecycle: lifecycle);

        Assert.True(exitCode == 0, output.ToString());
        Assert.Equal(["validate", "lock", "recovery", "gateway", "session", "clean"], lifecycle.Calls);
        Assert.True(lifecycle.Cleaner.Cleared);
        Assert.Equal(SetupPhase.Ready, runtime.SetupState.Read(runtime.ApplicationId).Record!.Phase);
        Assert.Contains(
            "not proven clean",
            output.ToString(),
            StringComparison.Ordinal);
        Assert.Contains(
            diagnostics,
            text => text.Contains("did not prove a pristine machine", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ForcedFreshSetupContinuesWhenTeardownThrowsARecoverableFailure()
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        SessionRuntime runtime = CreateSessionRuntime();
        var lifecycle = new FailingFreshLifecycle(runtime)
        {
            TeardownException = new SessionStateException(
                SessionStateFault.Unreadable,
                "session.json cannot be read")
        };
        using var output = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            CreateSetupOptions(applicationDirectory),
            ["setup", "--fresh", "--force"],
            _ => { },
            output,
            TextWriter.Null,
            installationLifecycle: lifecycle);

        Assert.True(exitCode == 0, output.ToString());
        Assert.True(lifecycle.Cleaner.Cleared);
        Assert.Contains(
            "session.json cannot be read",
            output.ToString(),
            StringComparison.Ordinal);

        // The warning is rendered inside a note callout, so the renderer owns
        // where it breaks lines. Flatten the box gutters and wrapping before
        // asserting, and assert the whole sentence rather than a fragment that
        // happens to survive a particular line break.
        Assert.Contains(
            "because the record of what we owned is gone.",
            FlattenRenderedText(output.ToString()),
            StringComparison.Ordinal);
    }

    private static string FlattenRenderedText(string value) =>
        System.Text.RegularExpressions.Regex.Replace(
            value.Replace('|', ' ').Replace('\u2502', ' '),
            @"\s+",
            " ");

    [Fact]
    public async Task FreshResetReportPreservesReadableResidualIdentityOutsideClearedState()
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        SessionRuntime runtime = CreateSessionRuntime();
        const string oldSandboxId = "iso:residual-session";
        new SessionStateStore(runtime.Paths.SessionStatePath).Write(new SessionRecord
        {
            SchemaVersion = SessionStateStore.CurrentSchemaVersion,
            SandboxId = oldSandboxId,
            ApplicationId = runtime.ApplicationId,
            AgentUserName = "agent_old",
            AgentUserSid = "S-1-5-21-0-0-0-1010",
            WorkspacePath = Path.Combine(_testDirectory, "old-workspace"),
            Generation = "test-generation",
            CreatedUtc = DateTimeOffset.UtcNow
        });
        var lifecycle = new FailingFreshLifecycle(runtime)
        {
            TeardownResult = new TeardownResult(false, "Backend unavailable.")
        };
        lifecycle.Cleaner.Cleanup = () => File.Delete(runtime.Paths.SessionStatePath);
        using var output = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            CreateSetupOptions(applicationDirectory),
            ["setup", "--fresh", "--force"],
            _ => { },
            output,
            TextWriter.Null,
            installationLifecycle: lifecycle);

        Assert.True(exitCode == 0, output.ToString());
        string reportPath = runtime.Paths.PreResetReportPath;
        try
        {
            string report = await File.ReadAllTextAsync(reportPath);
            Assert.Contains($"sessionSandboxId={oldSandboxId}", report, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(reportPath);
        }
    }

    [Fact]
    public async Task ProductionCleanupPreservesEveryResetReportForCollectLogs()
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        SessionRuntime runtime = CreateSessionRuntime();
        const string oldSandboxId = "iso:production-cleaner-residual";
        new SessionStateStore(runtime.Paths.SessionStatePath).Write(new SessionRecord
        {
            SchemaVersion = SessionStateStore.CurrentSchemaVersion,
            SandboxId = oldSandboxId,
            ApplicationId = runtime.ApplicationId,
            AgentUserName = "agent_old",
            AgentUserSid = "S-1-5-21-0-0-0-1010",
            WorkspacePath = Path.Combine(_testDirectory, "old-workspace"),
            Generation = "test-generation",
            CreatedUtc = DateTimeOffset.UtcNow
        });
        string productStateRoot = Path.Combine(_testDirectory, "product-state");
        Directory.CreateDirectory(productStateRoot);
        var lifecycle = new FailingFreshLifecycle(runtime)
        {
            TeardownResult = new TeardownResult(false, "Backend unavailable."),
            StateCleaner = new InstallationStateCleaner(runtime.Paths, productStateRoot)
        };
        HostOptions options = CreateSetupOptions(applicationDirectory);
        using var output = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            options,
            ["setup", "--fresh", "--force"],
            _ => { },
            output,
            TextWriter.Null,
            installationLifecycle: lifecycle);

        Assert.True(exitCode == 0, output.ToString());
        string replacementSandboxId = runtime.SetupState
            .Read(runtime.ApplicationId)
            .Record!
            .SandboxId!;

        var secondLifecycle = new FailingFreshLifecycle(runtime)
        {
            TeardownResult = new TeardownResult(false, "Backend unavailable."),
            StateCleaner = new InstallationStateCleaner(runtime.Paths, productStateRoot)
        };
        using var secondOutput = new StringWriter();
        int secondExitCode = await Program.RunControlAsync(
            options,
            ["setup", "--fresh", "--force"],
            _ => { },
            secondOutput,
            TextWriter.Null,
            installationLifecycle: secondLifecycle);

        Assert.True(secondExitCode == 0, secondOutput.ToString());
        ((FakeMxcSessionClient)runtime.Backend).ExecuteBehavior = _ =>
            Task.FromResult(new MxcExecutionResult(1, string.Empty, "guest collection unavailable"));
        string bundlePath = Path.Combine(_testDirectory, "post-reset.zip");
        DiagnosticsBundleResult bundle = await GatewayRuntime.Create(
            options,
            runtime.Paths,
            runtime,
            _ => { })
            .CollectLogsAsync(bundlePath, environment: null, new RecordingProgress(), CancellationToken.None);
        Assert.Equal(bundlePath, bundle.BundlePath);
        using ZipArchive archive = ZipFile.OpenRead(bundlePath);
        ZipArchiveEntry report = Assert.Single(
            archive.Entries,
            entry => entry.FullName == "host/pre-reset.log");
        using var reader = new StreamReader(report.Open());
        string reportText = await reader.ReadToEndAsync();
        Assert.Contains(
            $"sessionSandboxId={oldSandboxId}",
            reportText,
            StringComparison.Ordinal);
        Assert.Contains(
            $"sessionSandboxId={replacementSandboxId}",
            reportText,
            StringComparison.Ordinal);
        Assert.Equal(
            2,
            reportText.Split(
                "--- pre-reset snapshot ---",
                StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public async Task ForcedFreshSetupRecreatesDiagnosticsWithTheResidualWarning()
    {
        SessionRuntime runtime = CreateSessionRuntime();
        string baseDirectory = Path.Combine(_testDirectory, "base");
        string applicationDirectory = Path.Combine(baseDirectory, "app");
        string runtimeDirectory = Path.Combine(baseDirectory, "runtime");
        Directory.CreateDirectory(applicationDirectory);
        Directory.CreateDirectory(runtimeDirectory);
        await File.WriteAllTextAsync(Path.Combine(applicationDirectory, "openclaw.mjs"), "fixture");
        string architecture = System.Runtime.InteropServices.RuntimeInformation
            .ProcessArchitecture == System.Runtime.InteropServices.Architecture.X64
                ? "x64"
                : "arm64";
        await File.WriteAllTextAsync(
            Path.Combine(runtimeDirectory, $"node-v24.20.0-win-{architecture}.zip"),
            "fixture");
        var lifecycle = new FailingFreshLifecycle(runtime)
        {
            TeardownResult = new TeardownResult(false, "Owned backend cleanup remains unresolved.")
        };
        lifecycle.Cleaner.Cleanup = () => Directory.Delete(runtime.Paths.StateRoot, recursive: true);
        string logPath = Path.Combine(runtime.Paths.StateRoot, "Logs", "openclaw.log");
        using var diagnostics = HostDiagnosticLog.Create(logPath);
        diagnostics.Write("Host started through the clawctl entrypoint.");
        using var output = new StringWriter();
        HostStartup startup = new()
        {
            Entrypoint = HostEntrypoint.Control,
            CreateDiagnostics = () => diagnostics,
            BaseDirectory = baseDirectory,
            Output = output,
            Error = TextWriter.Null,
            InstallationLifecycle = lifecycle
        };

        int exitCode = await Program.RunAsync(["setup", "--fresh", "--force"], startup);

        Assert.True(exitCode == 0, output.ToString());
        string diagnosticsText = await File.ReadAllTextAsync(logPath);
        Assert.Contains("did not prove a pristine machine", diagnosticsText, StringComparison.Ordinal);
        Assert.DoesNotContain("Host started through", diagnosticsText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ForcedFreshSetupStillStopsWhenLocalCleanupFails()
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        SessionRuntime runtime = CreateSessionRuntime();
        var lifecycle = new FailingFreshLifecycle(runtime)
        {
            TeardownResult = new TeardownResult(false, "Owned backend cleanup could not be confirmed."),
            CleanerException = new UnauthorizedAccessException("state root is denied")
        };
        using var output = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            CreateSetupOptions(applicationDirectory),
            ["setup", "--fresh", "--force"],
            _ => { },
            output,
            TextWriter.Null,
            installationLifecycle: lifecycle);

        Assert.Equal(1, exitCode);
        Assert.Equal(["validate", "lock", "recovery", "gateway", "session", "clean"], lifecycle.Calls);
        Assert.Null(runtime.SetupState.Read(runtime.ApplicationId).Record);
        string text = FlattenRenderedText(output.ToString());
        Assert.Contains("could not confirm external cleanup", text, StringComparison.Ordinal);
        Assert.Contains("state root is denied", text, StringComparison.Ordinal);
        Assert.DoesNotContain("package-local state cleared", text, StringComparison.Ordinal);
        Assert.DoesNotContain("isolated session is ready", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ForcedFreshSetupCancellationDoesNotClearOrProvision()
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        SessionRuntime runtime = CreateSessionRuntime();
        var lifecycle = new FailingFreshLifecycle(runtime)
        {
            TeardownException = new OperationCanceledException()
        };
        using var output = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            CreateSetupOptions(applicationDirectory),
            ["setup", "--fresh", "--force"],
            _ => { },
            output,
            TextWriter.Null,
            installationLifecycle: lifecycle);

        Assert.Equal(1, exitCode);
        Assert.False(lifecycle.Cleaner.Cleared);
        Assert.Null(runtime.SetupState.Read(runtime.ApplicationId).Record);
        Assert.Contains("cancelled", output.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FreshSetupProvisionFailureDoesNotClaimReady()
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        SessionRuntime runtime = CreateSessionRuntime();
        ((FakeMxcSessionClient)runtime.Backend).ExecuteBehavior = _ =>
        {
            string requestPath = Directory.GetFiles(
                ((FakeMxcSessionClient)runtime.Backend).Metadata!.EphemeralWorkspacePath,
                "runtime-*.json").Single();
            SessionRuntimeInstallRequest request = SessionRuntimeProtocol.ReadRequest(
                File.ReadAllText(requestPath));
            File.WriteAllText(
                SessionLaunchProtocol.ResultPathFor(requestPath),
                SessionRuntimeProtocol.SerializeResult(new SessionRuntimeInstallResult
                {
                    RequestId = request.RequestId,
                    Error = "installer failed"
                }));
            return Task.FromResult(new MxcExecutionResult(1, string.Empty, string.Empty));
        };
        var lifecycle = new FailingFreshLifecycle(runtime)
        {
            TeardownSucceeds = true
        };
        using var output = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            CreateSetupOptions(applicationDirectory),
            ["setup", "--fresh"], _ => { }, output, TextWriter.Null, installationLifecycle: lifecycle);

        Assert.Equal(1, exitCode);
        Assert.Equal(
            ["validate", "lock", "recovery", "gateway", "session", "clean"],
            lifecycle.Calls);
        Assert.DoesNotContain("OpenClaw isolated session is ready.", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ForcedFreshProvisionFailureRetainsResidualCleanupWarning()
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        SessionRuntime runtime = CreateSessionRuntime();
        ((FakeMxcSessionClient)runtime.Backend).ExecuteBehavior = _ =>
        {
            WriteRuntimeInstallResult((FakeMxcSessionClient)runtime.Backend, 1);
            return Task.FromResult(new MxcExecutionResult(1, string.Empty, string.Empty));
        };
        var lifecycle = new FailingFreshLifecycle(runtime)
        {
            TeardownResult = new TeardownResult(false, "Backend cleanup remains unresolved.")
        };
        using var output = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            CreateSetupOptions(applicationDirectory),
            ["setup", "--fresh", "--force"],
            _ => { },
            output,
            TextWriter.Null,
            installationLifecycle: lifecycle);

        string text = FlattenRenderedText(output.ToString());
        Assert.Equal(1, exitCode);
        Assert.Contains("could not confirm external cleanup", text, StringComparison.Ordinal);
        Assert.Contains("package-local state cleared", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ForcedFreshCancellationRetainsResidualCleanupWarning()
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        SessionRuntime runtime = CreateSessionRuntime();
        ((FakeMxcSessionClient)runtime.Backend).ExecuteBehavior = _ =>
            throw new OperationCanceledException();
        var lifecycle = new FailingFreshLifecycle(runtime)
        {
            TeardownResult = new TeardownResult(false, "Backend cleanup remains unresolved.")
        };
        using var output = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            CreateSetupOptions(applicationDirectory),
            ["setup", "--fresh", "--force"],
            _ => { },
            output,
            TextWriter.Null,
            installationLifecycle: lifecycle);

        string text = FlattenRenderedText(output.ToString());
        Assert.Equal(1, exitCode);
        Assert.Contains("could not confirm external cleanup", text, StringComparison.Ordinal);
        Assert.Contains("cancelled", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("package-local state cleared", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RecoveryFailureReportsRuntimeInIsolatedSession()
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        SessionRuntime runtime = CreateSessionRuntime();
        var lifecycle = new FailingFreshLifecycle(runtime)
        {
            RecoveryResult = new GatewayPersistenceInstallResult(
                GatewayPersistenceState.ActionRequired,
                GatewayPersistenceLane.TaskScheduler,
                "Recovery registration failed.",
                Changed: false)
        };
        using var output = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            CreateSetupOptions(applicationDirectory),
            ["setup"],
            _ => { },
            output,
            TextWriter.Null,
            installationLifecycle: lifecycle);

        string text = output.ToString();
        Assert.Equal(1, exitCode);
        Assert.Contains("installed in the isolated session", text, StringComparison.Ordinal);
        Assert.DoesNotContain("installed in the host", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConcurrentFreshSetupReportsBusyWithoutStartingAnotherReset()
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        SessionRuntime runtime = CreateSessionRuntime();
        FakeMxcSessionClient backend = (FakeMxcSessionClient)runtime.Backend;
        var lifecycle = new FailingFreshLifecycle(runtime)
        {
            TeardownSucceeds = true,
        };
        backend.ExecuteBehavior = async _ =>
        {
            lifecycle.ProvisionStarted.TrySetResult();
            await lifecycle.AllowProvision.Task.ConfigureAwait(false);
            WriteRuntimeInstallResult(backend, 0);
            return new MxcExecutionResult(0, string.Empty, string.Empty);
        };
        var firstOutput = new StringWriter();
        Task<int> first = Program.RunControlAsync(
            CreateSetupOptions(applicationDirectory),
            ["setup", "--fresh"], _ => { }, firstOutput, TextWriter.Null, installationLifecycle: lifecycle);
        await lifecycle.ProvisionStarted.Task
            .WaitAsync(TimeSpan.FromSeconds(10))
            .ConfigureAwait(true);
        using var secondOutput = new StringWriter();

        int second = await Program.RunControlAsync(
            CreateSetupOptions(applicationDirectory),
            ["setup", "--fresh"], _ => { }, secondOutput, TextWriter.Null, installationLifecycle: lifecycle);
        lifecycle.AllowProvision.TrySetResult();

        Assert.Equal(0, await first.ConfigureAwait(true));
        firstOutput.Dispose();
        Assert.Equal(1, second);
        Assert.Equal(1, lifecycle.TeardownCount);
        Assert.Contains(
            "another OpenClaw process",
            secondOutput.ToString(),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SetupReportsMissingApplicationBeforeProbingSupport()
    {
        bool supportProbed = false;
        SessionRuntime runtime = CreateSessionRuntime();
        var lifecycle = new ProbeCountingLifecycle(runtime, () => supportProbed = true);

        await Assert.ThrowsAsync<FileNotFoundException>(
            () => Program.RunControlAsync(
                new HostOptions(null, null, []),
                ["setup"],
                _ => { },
                TextWriter.Null,
                TextWriter.Null,
                installationLifecycle: lifecycle));

        Assert.False(supportProbed);
    }

    [Fact]
    public async Task AgentReportsMissingApplicationBeforeProbingSupport()
    {
        bool supportProbed = false;

        await Assert.ThrowsAsync<FileNotFoundException>(
            () => Program.RunAgentAsync(
                new HostOptions(null, null, []),
                _ => { },
                probeReadiness: token =>
                {
                    supportProbed = true;
                    return SupportedHost(token);
                }));

        Assert.False(supportProbed);
    }

    [Fact]
    public async Task AgentFailsLoudlyOnAnUnsupportedWindowsBuild()
    {
        string applicationDirectory = Path.Combine(_testDirectory, "app");
        Directory.CreateDirectory(applicationDirectory);
        await File.WriteAllTextAsync(Path.Combine(applicationDirectory, "openclaw.mjs"), string.Empty);
        bool sessionRuntimeCreated = false;

        SessionException failure = await Assert.ThrowsAsync<SessionException>(
            () => Program.RunAgentAsync(
                new HostOptions(applicationDirectory, null, []),
                _ => { },
                _ =>
                {
                    sessionRuntimeCreated = true;
                    return CreateSessionRuntime();
                },
                probeReadiness: _ => Task.FromResult(new MxcReadinessReport(
                    "runtime",
                    null,
                    null,
                    MxcHostSupport.Unsupported,
                    null,
                    MxcSupportEvidence.HostBuild)),
                getPackageFamilyName: () => "OpenClaw.Gateway_test",
                readEnvironmentVariable: _ => null));

        Assert.False(sessionRuntimeCreated);
        AssertRecommendsNewerWindows(failure.Message);
    }

    [Fact]
    public async Task AgentIgnoresTheRemovedSessionOptOutVariable()
    {
        string applicationDirectory = Path.Combine(_testDirectory, "app");
        Directory.CreateDirectory(applicationDirectory);
        await File.WriteAllTextAsync(Path.Combine(applicationDirectory, "openclaw.mjs"), string.Empty);
        bool sessionRuntimeCreated = false;

        // A stale OPENCLAW_SESSION=0 must not reopen the removed host path.
        await Assert.ThrowsAsync<SessionException>(() => Program.RunAgentAsync(
            new HostOptions(applicationDirectory, null, []),
            _ => { },
            _ =>
            {
                sessionRuntimeCreated = true;
                return CreateSessionRuntime();
            },
            probeReadiness: _ => Task.FromResult(new MxcReadinessReport(
                "runtime",
                null,
                null,
                MxcHostSupport.Unsupported,
                null,
                MxcSupportEvidence.HostBuild)),
            getPackageFamilyName: () => "OpenClaw.Gateway_test",
            readEnvironmentVariable: name =>
                name == "OPENCLAW_SESSION" ? "0" : null));

        Assert.False(sessionRuntimeCreated);
    }

    [Fact]
    public async Task BrowserLaunchSucceedsWhenShellExecutionReturnsNoProcess()
    {
        await Program.LaunchBrowserAsync(
            "http://127.0.0.1:18789/#token=secret",
            _ => null);
    }

    [Fact]
    public async Task OpenWithoutSetupFailsNormallyWithoutStartingWork()
    {
        SessionRuntime runtime = CreateSessionRuntime();
        var lifecycle = new FailingFreshLifecycle(runtime);
        var backend = (FakeMxcSessionClient)runtime.Backend;
        bool browserLaunched = false;
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            new HostOptions(null, null, []),
            ["open"],
            _ => { },
            output,
            error,
            installationLifecycle: lifecycle,
            launchBrowserAsync: _ =>
            {
                browserLaunched = true;
                return Task.CompletedTask;
            });

        string text = FlattenRenderedText(output.ToString());
        Assert.Equal(1, exitCode);
        Assert.Contains("has not been set up", text, StringComparison.Ordinal);
        Assert.Contains("clawctl setup", text, StringComparison.Ordinal);
        Assert.DoesNotContain("This shouldn't happen", text, StringComparison.Ordinal);
        Assert.Equal(string.Empty, error.ToString());
        Assert.Empty(backend.Calls);
        Assert.False(browserLaunched);
    }

    [Fact]
    public async Task OpenWithIncompleteSetupFailsNormallyWithoutStartingWork()
    {
        SessionRuntime runtime = CreateSessionRuntime();
        runtime.SetupState.Write(new SetupRecord
        {
            ApplicationId = runtime.ApplicationId,
            Phase = SetupPhase.Preparing
        });
        var lifecycle = new FailingFreshLifecycle(runtime);
        var backend = (FakeMxcSessionClient)runtime.Backend;
        bool browserLaunched = false;
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            new HostOptions(null, null, []),
            ["open"],
            _ => { },
            output,
            error,
            installationLifecycle: lifecycle,
            launchBrowserAsync: _ =>
            {
                browserLaunched = true;
                return Task.CompletedTask;
            });

        string text = FlattenRenderedText(output.ToString());
        Assert.Equal(1, exitCode);
        Assert.Contains("setup is incomplete", text, StringComparison.Ordinal);
        Assert.Contains("clawctl setup", text, StringComparison.Ordinal);
        Assert.DoesNotContain("This shouldn't happen", text, StringComparison.Ordinal);
        Assert.Equal(string.Empty, error.ToString());
        Assert.Empty(backend.Calls);
        Assert.False(browserLaunched);
    }

    [Fact]
    public async Task OpenWithNoRunningGatewayDoesNotRunTheDashboardOrLaunchTheBrowser()
    {
        SessionRuntime runtime = await SetUpSessionAsync();
        var backend = (FakeMxcSessionClient)runtime.Backend;
        int initialBackendCalls = backend.Calls.Count;
        bool browserLaunched = false;
        using var output = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            new HostOptions(
                Path.Combine(_testDirectory, "app"),
                Path.Combine(_testDirectory, "node-v24.15.0-win-x64.zip"),
                []),
            ["open"],
            _ => { },
            output,
            TextWriter.Null,
            installationLifecycle: new StubbedRecoveryLifecycle(runtime),
            launchBrowserAsync: _ =>
            {
                browserLaunched = true;
                return Task.CompletedTask;
            });

        string text = FlattenRenderedText(output.ToString());
        Assert.Equal(1, exitCode);
        Assert.Contains("clawctl gateway-service start", text, StringComparison.Ordinal);
        Assert.Equal(initialBackendCalls, backend.Calls.Count);
        Assert.False(browserLaunched);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 64)]
    [InlineData(true, 64)]
    public async Task OpenReportsDashboardExitWithoutLaunchingBrowserOrLeakingCapture(
        bool json,
        int dashboardExitCode)
    {
        const string authenticatedUrl =
            "https://127.0.0.1/control#token=synthetic-dashboard-token";
        const string dashboardToken = "synthetic-dashboard-token";
        const string stderrSecret = "synthetic-dashboard-stderr-secret";
        string standardOutput =
            $$"""{"ok":false,"reason":"fixture-dashboard-failure","browserUrl":"{{authenticatedUrl}}"}""";
        string standardError = $"captured={stderrSecret}";

        DashboardExitOpenRun run = await RunOpenAfterDashboardExitAsync(
            json,
            dashboardExitCode,
            standardOutput,
            standardError);

        string rendered = json ? run.Output : FlattenRenderedText(run.Output);
        Assert.Equal(1, run.ExitCode);
        Assert.False(run.BrowserLaunched);
        if (json)
        {
            using JsonDocument result = JsonDocument.Parse(rendered);
            Assert.False(result.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("open", result.RootElement.GetProperty("command").GetString());
            Assert.Equal(
                $"the OpenClaw dashboard exited with code {dashboardExitCode}. " +
                "Run `clawctl collect-logs` and review the diagnostics bundle",
                result.RootElement.GetProperty("error").GetProperty("message").GetString());
        }
        else
        {
            Assert.Contains(
                $"the OpenClaw dashboard exited with code {dashboardExitCode}",
                rendered,
                StringComparison.Ordinal);
            Assert.DoesNotContain("This shouldn't happen", rendered, StringComparison.Ordinal);
        }

        string logText = string.Join(Environment.NewLine, run.Logs);
        Assert.DoesNotContain(authenticatedUrl, rendered, StringComparison.Ordinal);
        Assert.DoesNotContain(dashboardToken, rendered, StringComparison.Ordinal);
        Assert.DoesNotContain(stderrSecret, rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-dashboard-failure", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain(authenticatedUrl, run.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(dashboardToken, run.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(stderrSecret, run.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(authenticatedUrl, logText, StringComparison.Ordinal);
        Assert.DoesNotContain(dashboardToken, logText, StringComparison.Ordinal);
        Assert.DoesNotContain(stderrSecret, logText, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-dashboard-failure", logText, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(run.WorkspacePath, "launch-*.json"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenNamesTheDiagnosticsNextStepWhenTheDashboardExitsNonzero(bool json)
    {
        DashboardExitOpenRun run = await RunOpenAfterDashboardExitAsync(
            json,
            dashboardExitCode: 1,
            standardOutput: """{"ok":false,"reason":"fixture-dashboard-failure"}""",
            standardError: string.Empty);

        Assert.Equal(1, run.ExitCode);
        Assert.False(run.BrowserLaunched);
        if (json)
        {
            using JsonDocument result = JsonDocument.Parse(run.Output);
            JsonElement root = result.RootElement;
            Assert.False(root.GetProperty("ok").GetBoolean());
            Assert.Equal("open", root.GetProperty("command").GetString());
            Assert.Equal("running", root.GetProperty("gateway").GetProperty("state").GetString());
            Assert.Equal("cli_error", root.GetProperty("error").GetProperty("type").GetString());
            Assert.Equal(
                "the OpenClaw dashboard exited with code 1. " +
                "Run `clawctl collect-logs` and review the diagnostics bundle",
                root.GetProperty("error").GetProperty("message").GetString());
        }
        else
        {
            string rendered = FlattenRenderedText(run.Output);
            Assert.Contains(
                "the OpenClaw dashboard exited with code 1. " +
                "Run `clawctl collect-logs` and review the diagnostics bundle.",
                rendered,
                StringComparison.Ordinal);
            Assert.DoesNotContain("This shouldn't happen", rendered, StringComparison.Ordinal);
        }

        Assert.Contains(
            "The Control UI cannot be opened: The OpenClaw dashboard exited with code 1.",
            run.Logs);
    }

    private sealed record DashboardExitOpenRun(
        int ExitCode,
        string Output,
        string Error,
        IReadOnlyList<string> Logs,
        bool BrowserLaunched,
        string WorkspacePath);

    // Runs `clawctl open` against a running gateway whose dashboard child the
    // session host reports as launched and exited with the given code.
    private async Task<DashboardExitOpenRun> RunOpenAfterDashboardExitAsync(
        bool json,
        int dashboardExitCode,
        string standardOutput,
        string standardError)
    {
        SessionRuntime runtime = await SetUpSessionAsync().ConfigureAwait(false);
        SessionRecord session = runtime.RequireSetup();
        var backend = (FakeMxcSessionClient)runtime.Backend;
        var logs = new List<string>();
        bool browserLaunched = false;
        File.WriteAllText(
            Path.Combine(_testDirectory, "node-v24.20.0-win-x64.zip"),
            "fixture");

        runtime.GatewayState.Write(new GatewayRecord
        {
            SandboxId = session.SandboxId,
            ProcessId = 42,
            ProcessStartTimeUtc = DateTimeOffset.UtcNow,
            HelperPath = runtime.HelperPath,
            ObservedPorts = [],
        });
        backend.ExecuteBehavior = _ =>
        {
            string workspace = backend.Metadata!.EphemeralWorkspacePath;
            string[] inspectionRequests = Directory.GetFiles(workspace, "inspect-*.json");
            if (inspectionRequests.Length == 1)
            {
                string inspectionRequestPath = inspectionRequests[0];
                SessionInspectRequest inspectionRequest = SessionInspectProtocol.ReadRequest(
                    File.ReadAllText(inspectionRequestPath));
                File.WriteAllText(
                    SessionLaunchProtocol.ResultPathFor(inspectionRequestPath),
                    SessionInspectProtocol.SerializeResult(new SessionInspectResult
                    {
                        RequestId = inspectionRequest.RequestId,
                        ProcessFound = true,
                        StartTimeMatches = true,
                        PortListening = true,
                        ListeningPorts = [],
                        ListenerOwned = true,
                    }));
                return Task.FromResult(new MxcExecutionResult(0, string.Empty, string.Empty));
            }

            string requestPath = Directory.GetFiles(workspace, "launch-*.json")
                .Single(path => !path.EndsWith(".result.json", StringComparison.Ordinal));
            SessionLaunchRequest request = SessionLaunchProtocol.ReadRequest(
                File.ReadAllText(requestPath));
            File.WriteAllText(
                SessionLaunchProtocol.ResultPathFor(requestPath),
                SessionLaunchProtocol.SerializeResult(new SessionLaunchResult
                {
                    RequestId = request.RequestId,
                    Launched = true,
                    ExitCode = dashboardExitCode,
                }));
            return Task.FromResult(new MxcExecutionResult(
                dashboardExitCode,
                standardOutput,
                standardError));
        };
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            new HostOptions(
                Path.Combine(_testDirectory, "app"),
                Path.Combine(_testDirectory, "node-v24.20.0-win-x64.zip"),
                []),
            json ? ["open", "--json"] : ["open"],
            logs.Add,
            output,
            error,
            installationLifecycle: new StubbedRecoveryLifecycle(runtime),
            launchBrowserAsync: _ =>
            {
                browserLaunched = true;
                return Task.CompletedTask;
            }).ConfigureAwait(false);

        return new DashboardExitOpenRun(
            exitCode,
            output.ToString(),
            error.ToString(),
            logs,
            browserLaunched,
            session.WorkspacePath!);
    }

    [Theory]
    [InlineData(51789, 51789, 0, false, 0, 1, true)]
    [InlineData(3000, 18789, 0, false, 1, 0, true)]
    [InlineData(18789, 18789, 0, true, 1, 0, true)]
    [InlineData(51789, 51789, 51790, false, 0, 1, false)]
    [InlineData(51789, 0, 0, false, 1, 0, false)]
    public async Task OpenBindsBrowserActivationToTheObservedGatewayAndCurrentSession(
        int handoffPort,
        int observedPort,
        int additionalObservedPort,
        bool replaceSessionBeforeValidation,
        int expectedExitCode,
        int expectedBrowserLaunches,
        bool expectedPortOverride)
    {
        SessionRuntime runtime = await SetUpSessionAsync();
        SessionRecord session = runtime.RequireSetup();
        var backend = (FakeMxcSessionClient)runtime.Backend;
        int[] observedPorts = observedPort == 0
            ? []
            : additionalObservedPort == 0
                ? [observedPort]
                : [observedPort, additionalObservedPort];
        string browserUrl = $"https://127.0.0.1:{handoffPort}/control#token=one-time-secret";
        var logs = new List<string>();
        var launchedUrls = new List<string>();
        SessionLaunchRequest? dashboardRequest = null;
        File.WriteAllText(
            Path.Combine(_testDirectory, "node-v24.20.0-win-x64.zip"),
            "fixture");
        string nativeRoot = Path.Combine(_testDirectory, "agent-native");
        Directory.CreateDirectory(nativeRoot);
        SetupRecord staged = runtime.SetupState.Read(runtime.ApplicationId).Record!;
        runtime.SetupState.Write(staged with { AgentNativeRoot = nativeRoot });

        runtime.GatewayState.Write(new GatewayRecord
        {
            SandboxId = session.SandboxId,
            ProcessId = 42,
            ProcessStartTimeUtc = DateTimeOffset.UtcNow,
            HelperPath = runtime.HelperPath,
            Port = 18789,
            ObservedPorts = observedPorts,
        });
        backend.ExecuteBehavior = _ =>
        {
            string workspace = backend.Metadata!.EphemeralWorkspacePath;
            string[] inspectionRequests = Directory.GetFiles(workspace, "inspect-*.json");
            if (inspectionRequests.Length == 1)
            {
                string inspectionRequestPath = inspectionRequests[0];
                SessionInspectRequest inspectionRequest = SessionInspectProtocol.ReadRequest(
                    File.ReadAllText(inspectionRequestPath));
                File.WriteAllText(
                    SessionLaunchProtocol.ResultPathFor(inspectionRequestPath),
                    SessionInspectProtocol.SerializeResult(new SessionInspectResult
                    {
                        RequestId = inspectionRequest.RequestId,
                        ProcessFound = true,
                        StartTimeMatches = true,
                        PortListening = true,
                        ListeningPorts = observedPorts,
                        ListenerOwned = true,
                    }));
                return Task.FromResult(new MxcExecutionResult(0, string.Empty, string.Empty));
            }

            string requestPath = Directory.GetFiles(workspace, "launch-*.json")
                .Single(path => !path.EndsWith(".result.json", StringComparison.Ordinal));
            SessionLaunchRequest request = SessionLaunchProtocol.ReadRequest(
                File.ReadAllText(requestPath));
            dashboardRequest = request;
            File.WriteAllText(
                SessionLaunchProtocol.ResultPathFor(requestPath),
                SessionLaunchProtocol.SerializeResult(new SessionLaunchResult
                {
                    RequestId = request.RequestId,
                    Launched = true,
                    ExitCode = 0,
                }));
            return Task.FromResult(new MxcExecutionResult(
                0,
                // Mirrors the packaged upstream `dashboard --json` field layout so the
                // handoff is validated against the shape the guest actually returns.
                $$"""
                {"ok":true,"url":"https://127.0.0.1:{{handoffPort}}/","httpUrl":"https://127.0.0.1:{{handoffPort}}/","wsUrl":"ws://127.0.0.1:{{handoffPort}}","port":{{handoffPort}},"tokenIncluded":false,"browserUrl":"{{browserUrl}}","browserBootstrapExpiresAtMs":1790019149639}
                """,
                string.Empty));
        };
        using var output = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            new HostOptions(
                Path.Combine(_testDirectory, "app"),
                Path.Combine(_testDirectory, "node-v24.20.0-win-x64.zip"),
                []),
            ["open", "--json"],
            logs.Add,
            output,
            TextWriter.Null,
            installationLifecycle: new StubbedRecoveryLifecycle(runtime),
            launchBrowserAsync: url =>
            {
                launchedUrls.Add(url);
                return Program.LaunchBrowserAsync(url, _ => null);
            },
            beforeBrowserValidation: replaceSessionBeforeValidation
                ? () => new SessionStateStore(runtime.Paths.SessionStatePath).Write(
                    session with { Generation = "replacement-generation" })
                : null);

        string rendered = output.ToString();
        Assert.Equal(expectedExitCode, exitCode);
        Assert.NotNull(dashboardRequest);
        Assert.Equal(
            [
                "--import",
                new Uri(Program.ResolveNativeRedirectPreloadPath()).AbsoluteUri,
                Path.Combine(_testDirectory, "app", "openclaw.mjs"),
                "dashboard",
                "--json"
            ],
            dashboardRequest.Arguments);
        Assert.Null(dashboardRequest.NodeOptionsSuffix);
        Assert.Equal(nativeRoot, dashboardRequest.NativeRootPath);
        foreach ((string name, string value) in OpenClawRuntimeEnvironment.BuildNativeRedirect(
            Path.Combine(_testDirectory, "app"),
            nativeRoot))
        {
            Assert.Equal(value, dashboardRequest.Environment![name]);
        }
        if (expectedPortOverride)
        {
            Assert.Equal(
                observedPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
                dashboardRequest.Environment![GatewayConfigurationStore.PortVariable]);
        }
        else
        {
            Assert.False(
                dashboardRequest.Environment!.ContainsKey(GatewayConfigurationStore.PortVariable));
        }
        Assert.Equal(expectedBrowserLaunches, launchedUrls.Count);
        if (expectedBrowserLaunches == 1)
        {
            Assert.Equal(browserUrl, launchedUrls[0]);
        }
        using JsonDocument result = JsonDocument.Parse(rendered);
        Assert.Equal(expectedExitCode == 0, result.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("open", result.RootElement.GetProperty("command").GetString());
        Assert.Equal("running", result.RootElement.GetProperty("gateway").GetProperty("state").GetString());
        Assert.DoesNotContain(browserUrl, rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("one-time-secret", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain(browserUrl, string.Join(Environment.NewLine, logs), StringComparison.Ordinal);
        Assert.DoesNotContain("one-time-secret", string.Join(Environment.NewLine, logs), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OpenRunningGatewayHandlesBrowserShellFailureWithoutLeakingTheAuthenticatedUrl()
    {
        SessionRuntime runtime = await SetUpSessionAsync();
        SessionRecord session = runtime.RequireSetup();
        var backend = (FakeMxcSessionClient)runtime.Backend;
        const string browserUrl = "https://127.0.0.1:18789/control#token=one-time-secret";
        var logs = new List<string>();
        File.WriteAllText(
            Path.Combine(_testDirectory, "node-v24.20.0-win-x64.zip"),
            "fixture");

        runtime.GatewayState.Write(new GatewayRecord
        {
            SandboxId = session.SandboxId,
            ProcessId = 42,
            ProcessStartTimeUtc = DateTimeOffset.UtcNow,
            HelperPath = runtime.HelperPath,
            Port = 18789,
            ObservedPorts = [18789],
        });
        backend.ExecuteBehavior = _ =>
        {
            string workspace = backend.Metadata!.EphemeralWorkspacePath;
            string[] inspectionRequests = Directory.GetFiles(workspace, "inspect-*.json");
            if (inspectionRequests.Length == 1)
            {
                string inspectionRequestPath = inspectionRequests[0];
                SessionInspectRequest inspectionRequest = SessionInspectProtocol.ReadRequest(
                    File.ReadAllText(inspectionRequestPath));
                File.WriteAllText(
                    SessionLaunchProtocol.ResultPathFor(inspectionRequestPath),
                    SessionInspectProtocol.SerializeResult(new SessionInspectResult
                    {
                        RequestId = inspectionRequest.RequestId,
                        ProcessFound = true,
                        StartTimeMatches = true,
                        PortListening = true,
                        ListeningPorts = [18789],
                        ListenerOwned = true,
                    }));
                return Task.FromResult(new MxcExecutionResult(0, string.Empty, string.Empty));
            }

            string requestPath = Directory.GetFiles(workspace, "launch-*.json")
                .Single(path => !path.EndsWith(".result.json", StringComparison.Ordinal));
            SessionLaunchRequest request = SessionLaunchProtocol.ReadRequest(
                File.ReadAllText(requestPath));
            File.WriteAllText(
                SessionLaunchProtocol.ResultPathFor(requestPath),
                SessionLaunchProtocol.SerializeResult(new SessionLaunchResult
                {
                    RequestId = request.RequestId,
                    Launched = true,
                    ExitCode = 0,
                }));
            return Task.FromResult(new MxcExecutionResult(
                0,
                $$"""{"ok":true,"browserUrl":"{{browserUrl}}"}""",
                string.Empty));
        };
        using var output = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            new HostOptions(
                Path.Combine(_testDirectory, "app"),
                Path.Combine(_testDirectory, "node-v24.20.0-win-x64.zip"),
                []),
            ["open", "--json"],
            logs.Add,
            output,
            TextWriter.Null,
            installationLifecycle: new StubbedRecoveryLifecycle(runtime),
            launchBrowserAsync: url => Program.LaunchBrowserAsync(
                url,
                _ => throw new NotSupportedException($"shell activation failed for {browserUrl}")));

        string rendered = output.ToString();
        Assert.NotEqual(0, exitCode);
        Assert.Contains("default browser could not be opened", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain(browserUrl, rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("one-time-secret", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain(browserUrl, string.Join(Environment.NewLine, logs), StringComparison.Ordinal);
        Assert.DoesNotContain("one-time-secret", string.Join(Environment.NewLine, logs), StringComparison.Ordinal);
    }

    [Fact]
    public async Task UndeterminedSupportStillProvisionsTheSession()
    {
        string applicationDirectory = Path.Combine(_testDirectory, "app");
        Directory.CreateDirectory(applicationDirectory);
        await File.WriteAllTextAsync(Path.Combine(applicationDirectory, "openclaw.mjs"), string.Empty);
        bool sessionRuntimeCreated = false;

        await Assert.ThrowsAsync<SessionException>(() => Program.RunAgentAsync(
            new HostOptions(applicationDirectory, null, []),
            _ => { },
            _ =>
            {
                sessionRuntimeCreated = true;
                throw new SessionException("the backend decided");
            },
            probeReadiness: _ => Task.FromResult(new MxcReadinessReport(
                "runtime",
                null,
                null,
                MxcHostSupport.Unknown,
                null,
                MxcSupportEvidence.None,
                null,
                "the host detector could not run")),
            getPackageFamilyName: () => "OpenClaw.Gateway_test",
            readEnvironmentVariable: _ => null));

        Assert.True(sessionRuntimeCreated);
    }

    [Fact]
    public async Task SessionFailureSurfacesInsteadOfFallingBack()
    {
        string applicationDirectory = Path.Combine(_testDirectory, "app");
        Directory.CreateDirectory(applicationDirectory);
        await File.WriteAllTextAsync(Path.Combine(applicationDirectory, "openclaw.mjs"), string.Empty);

        SessionException failure = await Assert.ThrowsAsync<SessionException>(
            () => Program.RunAgentAsync(
                new HostOptions(applicationDirectory, null, []),
                _ => { },
                _ => throw new SessionException("setup failed"),
                _ => Task.FromResult(new MxcReadinessReport(
                    "runtime",
                    null,
                    null,
                    MxcHostSupport.Supported,
                    null,
                    MxcSupportEvidence.HostBuild)),
                () => "OpenClaw.Gateway_test",
                _ => null));

        Assert.Equal("setup failed", failure.Message);
    }

    [Fact]
    public async Task TeardownKeepsTheOwnedSessionWhenRecoveryDeletionFails()
    {
        SessionRuntime runtime = await SetUpSessionAsync().ConfigureAwait(true);
        var scheduler = new Gateway.FakeGatewayTaskScheduler
        {
            DeleteResult = GatewayTaskOperation.Failure("Access is denied."),
        };
        TeardownOrchestrator orchestrator = CreateTeardownOrchestrator(runtime, _ => { }, scheduler);

        TeardownResult result = await orchestrator.RunAsync(
            runtime.HelperPath,
            force: false,
            CancellationToken.None).ConfigureAwait(true);

        Assert.False(result.Succeeded);
        Assert.Contains("Logon recovery could not be fully removed.", result.Message, StringComparison.Ordinal);
        Assert.Contains("Access is denied.", result.Detail, StringComparison.Ordinal);
        Assert.NotNull(runtime.SetupState.Read(runtime.ApplicationId).Record);
        Assert.NotNull(runtime.Coordinator.GetRecordedStatus().Record);
        Assert.Contains(scheduler.Calls, call => call.StartsWith("delete:", StringComparison.Ordinal));
        FakeMxcSessionClient backend = (FakeMxcSessionClient)runtime.Backend;
        Assert.DoesNotContain(backend.Calls, call => call.StartsWith("stop:", StringComparison.Ordinal));
        Assert.DoesNotContain(backend.Calls, call => call.StartsWith("deprovision:", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TeardownPreservesTheLocatorWithoutBackendCallsWhenOwnershipIsMissing(bool force)
    {
        SessionRuntime runtime = await SetUpSessionAsync().ConfigureAwait(true);
        File.Delete(runtime.Paths.SessionStatePath);
        byte[] evidence = await File.ReadAllBytesAsync(runtime.Paths.SetupStatePath).ConfigureAwait(true);
        var backend = (FakeMxcSessionClient)runtime.Backend;
        backend.Calls.Clear();
        var scheduler = new Gateway.FakeGatewayTaskScheduler();
        TeardownOrchestrator orchestrator = CreateTeardownOrchestrator(runtime, _ => { }, scheduler);

        await Assert.ThrowsAsync<UnownedSetupEvidenceException>(
            () => orchestrator.RunAsync(runtime.HelperPath, force, CancellationToken.None))
            .ConfigureAwait(true);

        Assert.Empty(backend.Calls);
        Assert.Empty(scheduler.Calls);
        Assert.Equal(evidence, await File.ReadAllBytesAsync(runtime.Paths.SetupStatePath).ConfigureAwait(true));
    }

    // The refusal names the evidence to keep and the deliberate recovery, so
    // it must not end with "This shouldn't happen. Please report it".
    [Theory]
    [InlineData("teardown", "--force")]
    [InlineData("pwsh", "--command")]
    public async Task MissingOwnershipRefusalIsNotReportedAsADefect(string command, string option)
    {
        SessionRuntime runtime = await SetUpSessionAsync().ConfigureAwait(true);
        File.Delete(runtime.Paths.SessionStatePath);
        byte[] evidence = await File.ReadAllBytesAsync(runtime.Paths.SetupStatePath).ConfigureAwait(true);
        var backend = (FakeMxcSessionClient)runtime.Backend;
        backend.Calls.Clear();
        var scheduler = new Gateway.FakeGatewayTaskScheduler();
        var lifecycle = new FailingFreshLifecycle(runtime)
        {
            Teardown = CreateTeardownOrchestrator(runtime, _ => { }, scheduler),
            ExpectsHeldLock = false
        };
        using var error = new StringWriter();
        HostStartup startup = new()
        {
            Entrypoint = HostEntrypoint.Control,
            CreateDiagnostics = () => HostDiagnosticLog.Create(
                Path.Combine(_testDirectory, "logs", "openclaw.log")),
            BaseDirectory = _testDirectory,
            Output = TextWriter.Null,
            Error = error,
            InstallationLifecycle = lifecycle
        };
        string[] arguments = option == "--command"
            ? [command, option, "Get-Date", "--no-color"]
            : [command, option, "--no-color"];

        int exitCode = await Program.RunAsync(arguments, startup);

        string text = FlattenRenderedText(error.ToString());
        Assert.Equal(1, exitCode);
        Assert.Contains("setup evidence remains", text, StringComparison.Ordinal);
        Assert.DoesNotContain("shouldn't happen", text, StringComparison.Ordinal);
        Assert.Empty(backend.Calls);
        Assert.Empty(scheduler.Calls);
        Assert.Equal(evidence, await File.ReadAllBytesAsync(runtime.Paths.SetupStatePath).ConfigureAwait(true));
    }

    [Fact]
    public async Task TeardownRemovesOwnedSessionAfterIdempotentRecoveryCleanup()
    {
        SessionRuntime runtime = await SetUpSessionAsync().ConfigureAwait(true);
        var scheduler = new Gateway.FakeGatewayTaskScheduler();
        TeardownOrchestrator orchestrator = CreateTeardownOrchestrator(runtime, _ => { }, scheduler);

        TeardownResult result = await orchestrator.RunAsync(
            runtime.HelperPath,
            force: false,
            CancellationToken.None).ConfigureAwait(true);

        Assert.True(result.Succeeded);
        Assert.True(result.SessionRemoved);
        Assert.Equal(SetupStateFault.Missing, runtime.SetupState.Read(runtime.ApplicationId).Fault);
        Assert.Null(runtime.Coordinator.GetRecordedStatus().Record);
        FakeMxcSessionClient backend = (FakeMxcSessionClient)runtime.Backend;
        Assert.Equal(1, backend.Calls.Count(call => call.StartsWith("stop:", StringComparison.Ordinal)));
        Assert.Equal(1, backend.Calls.Count(call => call.StartsWith("deprovision:", StringComparison.Ordinal)));

        TeardownResult repeated = await orchestrator.RunAsync(
            runtime.HelperPath,
            force: false,
            CancellationToken.None).ConfigureAwait(true);

        Assert.True(repeated.Succeeded);
        Assert.False(repeated.SessionRemoved);
        Assert.Equal(2, scheduler.Calls.Count(call => call.StartsWith("delete:", StringComparison.Ordinal)));
        Assert.Equal(1, backend.Calls.Count(call => call.StartsWith("stop:", StringComparison.Ordinal)));
        Assert.Equal(1, backend.Calls.Count(call => call.StartsWith("deprovision:", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TeardownCancelsPayloadPrewarmUnderTheLifecycleLock(bool lockAlreadyHeld)
    {
        var lifecycleLock = new Session.AlwaysFreeLock();
        SessionRuntime runtime = await SetUpSessionAsync(lifecycleLock).ConfigureAwait(true);
        bool cancelled = false;
        TeardownOrchestrator orchestrator = CreateTeardownOrchestrator(
            runtime,
            _ => { },
            cancelPayloadPrewarm: () =>
            {
                Assert.Equal(1, lifecycleLock.HeldCount);
                Assert.NotNull(runtime.SetupState.Read(runtime.ApplicationId).Record);
                cancelled = true;
            });

        TeardownResult result;
        if (lockAlreadyHeld)
        {
            using ISessionLockHandle handle = runtime.AcquireLifecycleLock();
            result = await orchestrator.RunUnderLockAsync(
                runtime.HelperPath, force: false, CancellationToken.None).ConfigureAwait(true);
        }
        else
        {
            result = await orchestrator.RunAsync(
                runtime.HelperPath, force: false, CancellationToken.None).ConfigureAwait(true);
        }

        Assert.True(result.Succeeded);
        Assert.True(cancelled);
        Assert.Equal(0, lifecycleLock.HeldCount);
        Assert.Equal(SetupStateFault.Missing, runtime.SetupState.Read(runtime.ApplicationId).Fault);
    }

    [Fact]
    public async Task APrewarmWaitingForSetupCannotReadAfterTeardownWinsTheLock()
    {
        SessionRuntime runtime = await SetUpSessionAsync().ConfigureAwait(true);
        string scope = Guid.NewGuid().ToString("N");
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool read = false;
        Task<PayloadPrewarmResult> worker;
        using (ISessionLockHandle handle = runtime.AcquireLifecycleLock())
        {
            worker = Task.Run(() => PayloadPrewarm.RunRegisteredPass(
                new NotifyingSessionLock(runtime.LifecycleLock, attempted),
                () => { _ = runtime.RequireSetup(); },
                scope,
                _ =>
                {
                    read = true;
                    throw new InvalidOperationException("A torn-down installation must not be read.");
                }));
            await attempted.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(true);
            TeardownOrchestrator teardown = CreateTeardownOrchestrator(
                runtime,
                _ => { },
                cancelPayloadPrewarm: () => PayloadPrewarm.SignalCancel(scope, _ => { }));

            TeardownResult result = await teardown.RunUnderLockAsync(
                runtime.HelperPath, force: false, CancellationToken.None).ConfigureAwait(true);

            Assert.True(result.Succeeded);
        }

        _ = await Assert.ThrowsAsync<SessionException>(
            () => worker.WaitAsync(TimeSpan.FromSeconds(10))).ConfigureAwait(true);
        Assert.False(read);
        Assert.Equal(SetupStateFault.Missing, runtime.SetupState.Read(runtime.ApplicationId).Fault);
    }

    private sealed class NotifyingSessionLock(
        ISessionLock inner,
        TaskCompletionSource attempted) : ISessionLock
    {
        public ISessionLockHandle? TryAcquire(TimeSpan timeout)
        {
            attempted.SetResult();
            return inner.TryAcquire(timeout);
        }
    }

    public void Dispose()
    {
        Directory.Delete(_testDirectory, recursive: true);
        GC.SuppressFinalize(this);
    }

    // Setup refuses to provision on a host that cannot isolate, so every test
    // that drives setup to completion has to state that this one can.
    private static Task<MxcReadinessReport> SupportedHost(CancellationToken _) =>
        Task.FromResult(new MxcReadinessReport(
            "runtime",
            null,
            null,
            MxcHostSupport.Supported,
            null,
            MxcSupportEvidence.HostBuild));

    private static Task<GatewayPersistenceInstallResult> RecoveryConfigured(
        Action<string> _,
        CancellationToken __) =>
        Task.FromResult(new GatewayPersistenceInstallResult(
            GatewayPersistenceState.Ready,
            GatewayPersistenceLane.TaskScheduler,
            "Logon recovery is configured.",
            Changed: true));

    // Teardown removes logon recovery as well as the session, so the test has
    // to supply a scheduler fixture rather than let it reach Task Scheduler.
    private TeardownOrchestrator CreateTeardownOrchestrator(
        SessionRuntime runtime,
        Action<string> log,
        Gateway.FakeGatewayTaskScheduler? scheduler = null,
        Action? cancelPayloadPrewarm = null)
    {
        string stateRoot = Path.Combine(_testDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stateRoot);
        var recovery = new GatewayPersistenceManager(
            scheduler ?? new Gateway.FakeGatewayTaskScheduler(),
            new GatewayPersistenceOptions(
                UserSid: "S-1-5-21-1",
                PackageFamilyName: "OpenClaw.Gateway_test",
                HelperPath: Path.Combine(stateRoot, "openclaw-gateway-recovery.exe"),
                LegacyLauncherPath: Path.Combine(stateRoot, "gateway-launcher.js"),
                StartupFolderPath: Path.Combine(stateRoot, "startup"),
                StateDirectory: stateRoot,
                StartupLinks: new Gateway.FakeStartupLinkStore()),
            log);
        var controller = new GatewayController(
            runtime.Coordinator,
            new SessionGatewayClient(runtime.Backend, log),
            runtime.GatewayState,
            _ => throw new InvalidOperationException(
                "Teardown must never start the gateway."),
            log,
            runtime.RequireSetup,
            runtime.LifecycleLock,
            record => runtime.StageHelper(record),
            (_, _) => throw new InvalidOperationException("Teardown must never restart the gateway."));

        return new TeardownOrchestrator(
            runtime.LifecycleLock,
            recovery,
            controller,
            runtime.Coordinator,
            runtime.GatewayState,
            new GatewayConfigurationStore(Path.Combine(stateRoot, "gateway-config.json")),
            runtime.SetupState,
            cancelPayloadPrewarm);
    }

    [Fact]
    public async Task CompletionPrintsBothScriptsWithoutStartingTheSession()
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        string completionDirectory = Path.Combine(
            applicationDirectory,
            "shell-completions");
        Directory.CreateDirectory(completionDirectory);
        const string openClawScript =
            "Register-ArgumentCompleter -Native -CommandName openclaw -ScriptBlock {}";
        await File.WriteAllTextAsync(
            Path.Combine(completionDirectory, "openclaw.ps1"),
            openClawScript).ConfigureAwait(true);
        using var output = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            new HostOptions(applicationDirectory, null, []),
            ["completion"],
            _ => { },
            output,
            TextWriter.Null,
            new FailIfWorkStartsLifecycle()).ConfigureAwait(true);

        Assert.Equal(0, exitCode);
        Assert.Contains(
            "Register-ArgumentCompleter -Native -CommandName clawctl",
            output.ToString(),
            StringComparison.Ordinal);
        Assert.Contains(openClawScript, output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompletionInstallUsesPackagedScriptWithoutStartingTheSession()
    {
        string applicationDirectory = await CreateApplicationAsync().ConfigureAwait(true);
        string completionDirectory = Path.Combine(
            applicationDirectory,
            "shell-completions");
        Directory.CreateDirectory(completionDirectory);
        const string openClawScript =
            "Register-ArgumentCompleter -Native -CommandName openclaw -ScriptBlock {}";
        await File.WriteAllTextAsync(
            Path.Combine(completionDirectory, "openclaw.ps1"),
            openClawScript).ConfigureAwait(true);
        string profile = Path.Combine(_testDirectory, "profile.ps1");
        SessionRuntime runtime = CreateSessionRuntime();

        int exitCode = await Program.RunControlAsync(
            new HostOptions(applicationDirectory, null, []),
            ["completion", "--install", "--profile", profile],
            _ => { },
            TextWriter.Null,
            TextWriter.Null,
            new StubbedRecoveryLifecycle(runtime)).ConfigureAwait(true);

        Assert.Equal(0, exitCode);
        Assert.Empty(_lastSessionBackend!.Calls);
        string installedProfile = await File.ReadAllTextAsync(profile).ConfigureAwait(true);
        Assert.Contains(
            "Get-Command clawctl -CommandType Application",
            installedProfile,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            openClawScript,
            installedProfile,
            StringComparison.Ordinal);
        Assert.Equal(
            openClawScript,
            await File.ReadAllTextAsync(runtime.Paths.CompletionCachePath)
                .ConfigureAwait(true));
        Assert.False(Directory.Exists(Path.Combine(
            _lastSessionBackend.Metadata!.EphemeralWorkspacePath,
            ".openclaw")));
    }

    // A run that waits on the isolated session must say what it is gathering.
    // Redirected narration keeps one durable line per source on standard
    // error, in the order the bundle gathers them, leaving standard output to
    // carry only the result.
    [Fact]
    public async Task CollectLogsNarratesEachSourceAsItGathersIt()
    {
        SessionRuntime runtime = await SetUpSessionAsync().ConfigureAwait(true);
        RespondToCollection(_lastSessionBackend!);
        Directory.CreateDirectory(Path.GetDirectoryName(runtime.Paths.LogPath)!);
        await File.WriteAllTextAsync(runtime.Paths.LogPath, "host evidence").ConfigureAwait(true);
        string bundlePath = Path.Combine(_testDirectory, "narrated.zip");
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            CollectionOptions(),
            ["collect-logs", "--output", bundlePath],
            _ => { },
            output,
            error,
            new StubbedRecoveryLifecycle(runtime),
            packageDiagnostics: CreateCollectionDiagnostics()).ConfigureAwait(true);

        Assert.Equal(0, exitCode);
        Assert.Equal(
            [
                "Collecting redacted diagnostics.",
                "Collecting current-user package and command-alias diagnostics.",
                "Starting the isolated session.",
                "Collecting OpenClaw logs and configuration from the isolated session.",
                "Adding current-user package and command-alias diagnostics.",
                "Collecting the host diagnostic log.",
                "Collecting the setup record.",
                "Collecting the session record.",
                "Adding the OpenClaw logs and configuration from the isolated session."
            ],
            error.ToString()
                .Split('\n', StringSplitOptions.TrimEntries)
                .Where(line => line.Length > 0));
        string text = output.ToString();
        Assert.StartsWith("clawctl collect-logs", text.TrimStart(), StringComparison.Ordinal);
        Assert.Contains("host and session diagnostics", text, StringComparison.Ordinal);
        using ZipArchive archive = ZipFile.OpenRead(bundlePath);
        Assert.Contains(
            archive.Entries,
            entry => entry.FullName == "agent/logs/openclaw-2026-09-23.log");
    }

    [Theory]
    [InlineData("restore", false, "Verifying the state archive and previewing restoration.")]
    [InlineData("restore", true, "Verifying the state archive and previewing restoration.")]
    [InlineData("recover", false, "Inspecting the offline profile for recovery.")]
    [InlineData("recover", true, "Inspecting the offline profile for recovery.")]
    public async Task StateReplacementNarratesBeforeGuestWaitAndKeepsJsonQuiet(
        string command,
        bool json,
        string stage)
    {
        SessionRuntime runtime = await SetUpSessionAsync().ConfigureAwait(true);
        var backend = Assert.IsType<FakeMxcSessionClient>(runtime.Backend);
        string sourceProfile = Path.Combine(_testDirectory, "old-state");
        Directory.CreateDirectory(Path.Combine(sourceProfile, ".openclaw"));
        await File.WriteAllTextAsync(
            Path.Combine(sourceProfile, ".openclaw", "openclaw.json"),
            """{"gateway":{"mode":"local"}}""").ConfigureAwait(true);
        string archive = Path.Combine(_testDirectory, "retained.tar.gz");
        await File.WriteAllTextAsync(archive, "fixture archive").ConfigureAwait(true);
        using var output = new StringWriter();
        using var errors = new StringWriter();
        bool observedBeforeReply = false;
        backend.ExecuteBehavior = _ =>
        {
            string requestPath = Directory.GetFiles(
                backend.Metadata!.EphemeralWorkspacePath, "state-transfer-*.json", SearchOption.AllDirectories)
                .Single(path => !path.EndsWith(".result.json", StringComparison.Ordinal));
            SessionStateTransferRequest request =
                SessionStateTransferProtocol.ReadRequest(File.ReadAllText(requestPath));
            if (request.Action is SessionStateTransferAction.Preview or SessionStateTransferAction.Recover)
            {
                Assert.Empty(output.ToString());
                if (json)
                {
                    Assert.Empty(errors.ToString());
                }
                else
                {
                    Assert.Contains(stage, errors.ToString(), StringComparison.Ordinal);
                }
                observedBeforeReply = true;
            }
            File.WriteAllText(
                SessionLaunchProtocol.ResultPathFor(requestPath),
                SessionStateTransferProtocol.SerializeResult(new SessionStateTransferResult
                {
                    RequestId = request.RequestId,
                    ProfileDirectory = Path.Combine(_testDirectory, "current-profile"),
                    Phase = request.Action == SessionStateTransferAction.Inspect ? "inspected" : "preview"
                }));
            return Task.FromResult(new MxcExecutionResult(0, string.Empty, string.Empty));
        };
        List<string> arguments = [command, command == "restore" ? archive : sourceProfile, "--dry-run"];
        if (json)
        {
            arguments.Add("--json");
        }
        int exitCode = await Program.RunControlAsync(
            CreateSetupOptions(Path.Combine(_testDirectory, "app")),
            arguments, _ => { }, output, errors, new StubbedRecoveryLifecycle(runtime),
            archiveDirectory: Path.Combine(_testDirectory, "archives")).ConfigureAwait(true);
        Assert.Equal(0, exitCode);
        Assert.True(observedBeforeReply);
        Assert.DoesNotContain(stage, output.ToString(), StringComparison.Ordinal);
        if (json)
        {
            using JsonDocument result = JsonDocument.Parse(output.ToString());
            Assert.Equal(command, result.RootElement.GetProperty("command").GetString());
            Assert.Equal("preview", result.RootElement.GetProperty("stateTransfer").GetProperty("phase").GetString());
            Assert.Empty(errors.ToString());
        }
        else
        {
            Assert.Contains("preview", output.ToString(), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackupDryRunIsReportedAsAPreviewBecauseNoArchiveIsCreated(bool json)
    {
        SessionRuntime runtime = await SetUpSessionAsync().ConfigureAwait(true);
        var backend = Assert.IsType<FakeMxcSessionClient>(runtime.Backend);
        using var output = new StringWriter();
        using var errors = new StringWriter();
        backend.ExecuteBehavior = _ =>
        {
            string requestPath = Directory.GetFiles(
                backend.Metadata!.EphemeralWorkspacePath, "state-transfer-*.json", SearchOption.AllDirectories)
                .Single(path => !path.EndsWith(".result.json", StringComparison.Ordinal));
            SessionStateTransferRequest request =
                SessionStateTransferProtocol.ReadRequest(File.ReadAllText(requestPath));
            // The guest's dry-run capture reports its inventory without an archive or a phase.
            File.WriteAllText(
                SessionLaunchProtocol.ResultPathFor(requestPath),
                SessionStateTransferProtocol.SerializeResult(new SessionStateTransferResult
                {
                    RequestId = request.RequestId,
                    ProfileDirectory = Path.Combine(_testDirectory, "current-profile")
                }));
            return Task.FromResult(new MxcExecutionResult(0, string.Empty, string.Empty));
        };
        List<string> arguments = ["backup", "--dry-run"];
        if (json)
        {
            arguments.Add("--json");
        }

        int exitCode = await Program.RunControlAsync(
            CreateSetupOptions(Path.Combine(_testDirectory, "app")),
            arguments, _ => { }, output, errors, new StubbedRecoveryLifecycle(runtime),
            archiveDirectory: Path.Combine(_testDirectory, "archives")).ConfigureAwait(true);

        Assert.Equal(0, exitCode);
        if (json)
        {
            using JsonDocument result = JsonDocument.Parse(output.ToString());
            Assert.Equal("preview", result.RootElement.GetProperty("stateTransfer").GetProperty("phase").GetString());
        }
        else
        {
            Assert.Contains("preview", output.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("complete", output.ToString(), StringComparison.Ordinal);
        }
    }
    // Narration and the JSON document are separate streams, and a structured
    // run narrates nothing on either, so a caller parsing standard output and
    // collecting standard error sees only the document.
    [Fact]
    public async Task CollectLogsJsonKeepsTheAgentTailAndCompleteConfigurationWithoutNarration()
    {
        SessionRuntime runtime = await SetUpSessionAsync().ConfigureAwait(true);
        string agentLog = "old beginning\n" +
            new string('a', GatewayRuntime.MaximumGatewayFileBytes * 2) +
            "\nthe last agent line\n";
        string configText = "{\"gateway\":{\"mode\":\"local\"},\"padding\":\"" +
            new string('c', GatewayRuntime.MaximumGatewayFileBytes + 1) + "\"}";
        RespondToCollection(_lastSessionBackend!, agentLog, configText);
        string bundlePath = Path.Combine(_testDirectory, "structured.zip");
        using var output = new StringWriter();
        using var error = new StringWriter();

        int exitCode = await Program.RunControlAsync(
            CollectionOptions(),
            ["collect-logs", "--json", "--output", bundlePath],
            _ => { },
            output,
            error,
            new StubbedRecoveryLifecycle(runtime),
            packageDiagnostics: CreateCollectionDiagnostics()).ConfigureAwait(true);

        Assert.Equal(0, exitCode);
        Assert.Equal(string.Empty, error.ToString());
        using JsonDocument document = JsonDocument.Parse(output.ToString());
        Assert.Equal("collect-logs", document.RootElement.GetProperty("command").GetString());
        Assert.Equal(
            "host-and-session",
            document.RootElement.GetProperty("bundle").GetProperty("included").GetString());
        using ZipArchive archive = ZipFile.OpenRead(bundlePath);
        using (var packageReader = new StreamReader(archive.GetEntry("host/package-diagnostics.json")!.Open()))
        {
            using JsonDocument packages = JsonDocument.Parse(await packageReader.ReadToEndAsync().ConfigureAwait(true));
            Assert.Equal(2, packages.RootElement.GetProperty("inventory").GetProperty("packages").GetArrayLength());
        }
        using var logReader = new StreamReader(archive.GetEntry("agent/logs/openclaw-2026-09-23.log")!.Open());
        string kept = await logReader.ReadToEndAsync().ConfigureAwait(true);
        Assert.True(kept.Length <= GatewayRuntime.MaximumGatewayFileBytes);
        Assert.DoesNotContain("old beginning", kept, StringComparison.Ordinal);
        Assert.EndsWith("the last agent line\n", kept, StringComparison.Ordinal);
        using var configReader = new StreamReader(archive.GetEntry("agent/config/openclaw.json")!.Open());
        Assert.Equal(configText, await configReader.ReadToEndAsync().ConfigureAwait(true));
        using var manifestReader = new StreamReader(archive.GetEntry("manifest.txt")!.Open());
        Assert.Contains(
            "agent/logs/openclaw-2026-09-23.log: only the last 1024 KiB of ",
            await manifestReader.ReadToEndAsync().ConfigureAwait(true),
            StringComparison.Ordinal);
    }

    private static HostPackageDiagnostics CreateCollectionDiagnostics() =>
        new(_ => Task.FromResult(HostPackageDiagnosticsTests.Output()), HostPackageDiagnosticsTests.Collector);

    private HostOptions CollectionOptions() =>
        new(
            Path.Combine(_testDirectory, "app"),
            Path.Combine(_testDirectory, "node-v24.15.0-win-x64.zip"),
            []);

    // Stands in for the guest helper's collect mode: stage one log and the
    // configuration where the request asks, then report both as copied.
    private static void RespondToCollection(
        FakeMxcSessionClient backend,
        string logText = "gateway ready",
        string configText = """{"gateway":{"mode":"local"}}""")
    {
        backend.ExecuteBehavior = _ =>
        {
            string requestPath = Directory
                .GetFiles(backend.Metadata!.EphemeralWorkspacePath, "collect-*.json")
                .Single(path => !path.EndsWith(".result.json", StringComparison.Ordinal));
            SessionCollectRequest request = SessionCollectProtocol.ReadRequest(
                File.ReadAllText(requestPath));
            string logs = Path.Combine(request.DestinationDirectory!, "logs");
            Directory.CreateDirectory(logs);
            File.WriteAllText(Path.Combine(logs, "openclaw-2026-09-23.log"), logText);
            string config = Path.Combine(request.DestinationDirectory!, "config");
            Directory.CreateDirectory(config);
            File.WriteAllText(
                Path.Combine(config, "openclaw.json"),
                configText);
            File.WriteAllText(
                SessionLaunchProtocol.ResultPathFor(requestPath),
                SessionCollectProtocol.SerializeResult(new SessionCollectResult
                {
                    RequestId = request.RequestId,
                    Entries =
                    [
                        new SessionCollectEntry { Name = "logs", Copied = true },
                        new SessionCollectEntry { Name = "config", Copied = true }
                    ]
                }));
            return Task.FromResult(new MxcExecutionResult(0, string.Empty, string.Empty));
        };
    }

    private SessionRuntime CreateSessionRuntime(ISessionLock? lifecycleLock = null)
    {
        string stateRoot = Path.Combine(_testDirectory, "state");
        string baseDirectory = Path.Combine(_testDirectory, "base");
        Directory.CreateDirectory(baseDirectory);
        string workspace = Path.Combine(_testDirectory, "workspace");
        Directory.CreateDirectory(workspace);
        string helperPath = SessionRuntime.ResolveHelperPath(baseDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(helperPath)!);
        File.WriteAllText(helperPath, "fixture");
        var backend = new FakeMxcSessionClient
        {
            Metadata = new MxcProvisionMetadata(
                "agent_1",
                "S-1-5-21-0-0-0-1001",
                workspace)
        };
        backend.ExecuteBehavior = _ =>
        {
            WriteRuntimeInstallResult(backend, 0);
            return Task.FromResult(new MxcExecutionResult(0, string.Empty, string.Empty));
        };
        _lastSessionBackend = backend;
        return SessionRuntime.Create(
            HostPaths.ForRoot(stateRoot, "OpenClaw.Gateway_test"),
            () => throw new InvalidOperationException("The test backend must be supplied."),
            baseDirectory,
            _ => { },
            backend,
            lifecycleLock,
            isInteractiveLogon: () => _interactiveLogon);
    }

    private static void ConfigureGatewayLaunch(
        FakeMxcSessionClient backend,
        SessionInspectResult inspection,
        SessionConfigReadinessState? readiness = null)
    {
        backend.ExecuteBehavior = _ =>
        {
            string workspace = backend.Metadata!.EphemeralWorkspacePath;
            if (WriteStateInspectionResult(backend))
            {
                return Task.FromResult(new MxcExecutionResult(0, string.Empty, string.Empty));
            }
            string? readinessPath = Directory.GetFiles(workspace, "config-readiness-*.json")
                .SingleOrDefault();
            if (readinessPath is not null && readiness is { } readinessState)
            {
                SessionConfigReadinessRequest request = SessionConfigReadinessProtocol.ReadRequest(
                    File.ReadAllText(readinessPath));
                File.WriteAllText(
                    SessionLaunchProtocol.ResultPathFor(readinessPath),
                    SessionConfigReadinessProtocol.SerializeResult(new SessionConfigReadinessResult
                    {
                        RequestId = request.RequestId,
                        State = readinessState,
                        Reason = readinessState == SessionConfigReadinessState.StartupEligible
                            ? SessionConfigReadinessReason.GatewayModeLocal
                            : SessionConfigReadinessReason.GatewayModeMissing
                    }));
                return Task.FromResult(new MxcExecutionResult(0, string.Empty, string.Empty));
            }
            string? inspectPath = Directory.GetFiles(workspace, "inspect-*.json")
                .SingleOrDefault(path => !path.EndsWith(".result.json", StringComparison.Ordinal));
            if (inspectPath is not null)
            {
                SessionInspectRequest request = SessionInspectProtocol.ReadRequest(File.ReadAllText(inspectPath));
                File.WriteAllText(
                    SessionLaunchProtocol.ResultPathFor(inspectPath),
                    SessionInspectProtocol.SerializeResult(inspection with { RequestId = request.RequestId }));
            }
            else
            {
                string requestPath = Directory.GetFiles(workspace, "gateway-*.json")
                    .Single(path => !path.EndsWith(".result.json", StringComparison.Ordinal));
                SessionLaunchRequest request = SessionLaunchProtocol.ReadRequest(File.ReadAllText(requestPath));
                File.WriteAllText(
                    SessionLaunchProtocol.ResultPathFor(requestPath),
                    SessionLaunchProtocol.SerializeResult(new SessionLaunchResult
                    {
                        RequestId = request.RequestId,
                        Launched = true,
                        ProcessId = 1234,
                        ProcessStartTimeUtc = DateTimeOffset.UtcNow
                    }));
            }
            return Task.FromResult(new MxcExecutionResult(0, string.Empty, string.Empty));
        };
    }

    private async Task<SessionRuntime> SetUpSessionAsync(ISessionLock? lifecycleLock = null)
    {
        SessionRuntime runtime = CreateSessionRuntime(lifecycleLock);
        string applicationDirectory = Path.Combine(_testDirectory, "app");
        string archivePath = Path.Combine(_testDirectory, "node-v24.15.0-win-x64.zip");
        Directory.CreateDirectory(applicationDirectory);
        await File.WriteAllTextAsync(
            Path.Combine(applicationDirectory, "openclaw.mjs"),
            "console.log('fixture');").ConfigureAwait(false);
        await File.WriteAllTextAsync(archivePath, "fixture").ConfigureAwait(false);
        int exitCode = await Program.RunControlAsync(
            new HostOptions(applicationDirectory, archivePath, []),
            ["setup"],
            _ => { },
            TextWriter.Null,
            TextWriter.Null,
            new StubbedRecoveryLifecycle(runtime)).ConfigureAwait(false);

        Assert.Equal(0, exitCode);
        return runtime;
    }

    // Setup only reaches Ready once logon recovery is configured, and a test
    // must never register a real scheduled task. Everything else is left to
    // production behaviour so the fixture still exercises the real path.
    private sealed class StubbedRecoveryLifecycle(
        SessionRuntime runtime,
        GatewayPersistenceManager? recovery = null)
        : IInstallationLifecycle
    {
        private static readonly InstallationLifecycle Inner =
            InstallationLifecycle.Production;

        public SessionRuntime CreateRuntime(Action<string> log) => runtime;

        public Task EnsureSessionSupportedAsync(
            Action<string> log,
            CancellationToken cancellationToken) => Task.CompletedTask;

        public PackageRuntimeMetadata ValidatePackageRuntime(
            HostOptions options, SessionRuntime sessionRuntime) =>
            Inner.ValidatePackageRuntime(options, sessionRuntime);

        public ISessionLockHandle AcquireLifecycleLock(SessionRuntime sessionRuntime) =>
            Inner.AcquireLifecycleLock(sessionRuntime);

        public Task<TeardownResult> TeardownAsync(
            HostOptions options,
            SessionRuntime sessionRuntime,
            Action<string> log,
            bool lockAlreadyHeld,
            CancellationToken cancellationToken) =>
            Inner.TeardownAsync(options, sessionRuntime, log, lockAlreadyHeld, cancellationToken);

        public IInstallationStateCleaner CreateStateCleaner(SessionRuntime sessionRuntime) =>
            Inner.CreateStateCleaner(sessionRuntime);

        public Task<GatewayPersistenceInstallResult> InstallRecoveryAsync(
            Action<string> log,
            CancellationToken cancellationToken) =>
            recovery?.InstallAsync(cancellationToken) ?? Task.FromResult(new GatewayPersistenceInstallResult(
                GatewayPersistenceState.Ready,
                GatewayPersistenceLane.TaskScheduler,
                "Logon recovery is configured.",
                Changed: true));

        // Reported rather than queried, for the same reason the install is
        // stubbed: a test must not touch a real scheduled task.
        public Task<GatewayPersistenceStatus> GetRecoveryStatusAsync(
            Action<string> log,
            CancellationToken cancellationToken) =>
            recovery?.GetStatusAsync(cancellationToken) ?? Task.FromResult(new GatewayPersistenceStatus(
                GatewayPersistenceState.Ready,
                GatewayPersistenceLane.TaskScheduler,
                "Logon recovery is configured."));
    }

    private static string SandboxIdFor(string applicationId) =>
        $"iso:{Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(
            $"{{\"appId\":\"{applicationId}\"}}"))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_')}";

    private static void AssertRecommendsNewerWindows(string message)
    {
        Assert.Contains("newer version of Windows", message, StringComparison.Ordinal);
        Assert.Contains("Windows Update", message, StringComparison.Ordinal);
        Assert.Contains("#requirements", message, StringComparison.Ordinal);
    }

    private Task<int> RunAgentOnSupportedHostAsync(SessionRuntime runtime) =>
        Program.RunAgentAsync(
            CreateAgentOptions(),
            _ => { },
            _ => runtime,
            probeReadiness: SupportedHost,
            getPackageFamilyName: () => "OpenClaw.Gateway_test",
            readEnvironmentVariable: _ => null);

    private static void WriteRuntimeInstallResult(FakeMxcSessionClient backend, int exitCode)
    {
        string requestPath = Directory.GetFiles(backend.Metadata!.EphemeralWorkspacePath, "runtime-*.json")
            .Single();
        SessionRuntimeInstallRequest request = SessionRuntimeProtocol.ReadRequest(
            File.ReadAllText(requestPath));
        File.WriteAllText(
            SessionLaunchProtocol.ResultPathFor(requestPath),
            SessionRuntimeProtocol.SerializeResult(new SessionRuntimeInstallResult
            {
                RequestId = request.RequestId,
                ExecutablePath = @"C:\Users\agent_1\AppData\Local\OpenClawGatewayMSIX\agent-node\node.exe",
                Version = "24.20.0",
                ArchiveName = "node-v24.20.0-win-x64.zip",
                Error = exitCode == 0 ? null : "installer failed"
            }));
    }

    private HostOptions CreateAgentOptions()
    {
        string applicationDirectory = Path.Combine(_testDirectory, "agent-app");
        Directory.CreateDirectory(applicationDirectory);
        File.WriteAllText(
            Path.Combine(applicationDirectory, "openclaw.mjs"),
            "console.log('fixture');");
        return new HostOptions(applicationDirectory, null, ["--version"]);
    }

    private async Task<string> CreateApplicationAsync()
    {
        string applicationDirectory = Path.Combine(_testDirectory, Guid.NewGuid().ToString("N"), "app");
        Directory.CreateDirectory(applicationDirectory);
        await File.WriteAllTextAsync(Path.Combine(applicationDirectory, "openclaw.mjs"), "fixture")
            .ConfigureAwait(false);
        return applicationDirectory;
    }

    private HostOptions CreateSetupOptions(string applicationDirectory)
    {
        string archivePath = Path.Combine(_testDirectory, "node-v24.20.0-win-x64.zip");
        File.WriteAllText(archivePath, "fixture");
        return new HostOptions(applicationDirectory, archivePath, []);
    }

    private static void ConfigureConfigReadiness(
        FakeMxcSessionClient backend,
        SessionConfigReadinessState state,
        SessionConfigReadinessReason reason)
    {
        backend.ExecuteBehavior = _ =>
        {
            if (WriteStateInspectionResult(backend))
            {
                return Task.FromResult(new MxcExecutionResult(0, string.Empty, string.Empty));
            }
            string requestPath = Directory.GetFiles(
                backend.Metadata!.EphemeralWorkspacePath,
                "config-readiness-*.json").Single();
            SessionConfigReadinessRequest request =
                SessionConfigReadinessProtocol.ReadRequest(
                    File.ReadAllText(requestPath));
            File.WriteAllText(
                SessionLaunchProtocol.ResultPathFor(requestPath),
                SessionConfigReadinessProtocol.SerializeResult(
                    new SessionConfigReadinessResult
                    {
                        RequestId = request.RequestId,
                        State = state,
                        Reason = reason
                    }));
            return Task.FromResult(
                new MxcExecutionResult(0, string.Empty, string.Empty));
        };
    }

    private static bool WriteStateInspectionResult(FakeMxcSessionClient backend)
    {
        string[] paths = Directory.GetFiles(
            backend.Metadata!.EphemeralWorkspacePath, "state-transfer-*.json");
        if (paths.Length == 0)
        {
            return false;
        }
        string path = paths.Single();
        SessionStateTransferRequest request = SessionStateTransferProtocol.ReadRequest(File.ReadAllText(path));
        Assert.Equal(SessionStateTransferAction.Inspect, request.Action);
        File.WriteAllText(SessionLaunchProtocol.ResultPathFor(path),
            SessionStateTransferProtocol.SerializeResult(new SessionStateTransferResult
            {
                RequestId = request.RequestId,
                ProfileDirectory = @"C:\Users\agent_1"
            }));
        return true;
    }

    private sealed class FailingFreshLifecycle : IInstallationLifecycle
    {
        private readonly SessionRuntime _runtime;

        public FailingFreshLifecycle(SessionRuntime runtime)
        {
            _runtime = runtime;
        }

        public List<string> Calls { get; } = [];

        public RecordingCleaner Cleaner { get; } = new();

        public IInstallationStateCleaner? StateCleaner { get; init; }

        public Exception? CleanerException { get; init; }

        public Exception? TeardownException { get; init; }

        public TeardownResult? TeardownResult { get; init; }

        public TeardownOrchestrator? Teardown { get; init; }

        public bool TeardownSucceeds { get; init; }

        // Fresh setup holds the lifecycle lock before teardown; `clawctl
        // teardown` lets the orchestrator acquire it.
        public bool ExpectsHeldLock { get; init; } = true;

        public GatewayPersistenceInstallResult RecoveryResult { get; init; } =
            new(
                GatewayPersistenceState.Ready,
                GatewayPersistenceLane.TaskScheduler,
                "ready",
                false);

        public TaskCompletionSource ProvisionStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource AllowProvision { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int TeardownCount { get; private set; }

        public SessionRuntime CreateRuntime(Action<string> log) => _runtime;

        public Task EnsureSessionSupportedAsync(
            Action<string> log,
            CancellationToken cancellationToken) => Task.CompletedTask;

        public PackageRuntimeMetadata ValidatePackageRuntime(
            HostOptions options,
            SessionRuntime runtime)
        {
            Calls.Add("validate");
            return new PackageRuntimeMetadata("node.zip", new Version(24, 0), runtime.HelperPath);
        }

        public Task<TeardownResult> TeardownAsync(
            HostOptions options,
            SessionRuntime runtime,
            Action<string> log,
            bool lockAlreadyHeld,
            CancellationToken cancellationToken)
        {
            Calls.Add("recovery");
            Calls.Add("gateway");
            Calls.Add("session");
            TeardownCount++;
            Assert.Equal(ExpectsHeldLock, lockAlreadyHeld);
            if (Teardown is not null)
            {
                return lockAlreadyHeld
                    ? Teardown.RunUnderLockAsync(runtime.HelperPath, force: true, cancellationToken)
                    : Teardown.RunAsync(runtime.HelperPath, force: true, cancellationToken);
            }

            if (TeardownException is not null)
            {
                throw TeardownException;
            }

            if (TeardownResult is not null)
            {
                return Task.FromResult(TeardownResult);
            }

            return Task.FromResult(TeardownSucceeds
                ? new TeardownResult(Succeeded: true, Message: "Removed prior session.")
                : new TeardownResult(Succeeded: false, Message: "Recovery removal failed."));
        }

        public ISessionLockHandle AcquireLifecycleLock(SessionRuntime runtime)
        {
            Calls.Add("lock");
            if (Calls.Count(static call => call == "lock") > 1)
            {
                throw new SessionBusyException(TimeSpan.Zero);
            }

            return Teardown is not null
                ? runtime.AcquireLifecycleLock()
                : new RecordingLockHandle();
        }

        public IInstallationStateCleaner CreateStateCleaner(SessionRuntime runtime)
        {
            Calls.Add("clean");
            if (StateCleaner is not null)
            {
                return StateCleaner;
            }

            Cleaner.Exception = CleanerException;
            return Cleaner;
        }

        public Task<GatewayPersistenceInstallResult> InstallRecoveryAsync(
            Action<string> log,
            CancellationToken cancellationToken) =>
            Task.FromResult(RecoveryResult);

        public Task<GatewayPersistenceStatus> GetRecoveryStatusAsync(
            Action<string> log,
            CancellationToken cancellationToken) =>
            Task.FromResult(new GatewayPersistenceStatus(
                GatewayPersistenceState.Ready,
                GatewayPersistenceLane.TaskScheduler,
                "ready"));
    }

    private sealed class ProbeCountingLifecycle(SessionRuntime runtime, Action onProbe)
        : IInstallationLifecycle
    {
        public SessionRuntime CreateRuntime(Action<string> log) => runtime;

        public Task EnsureSessionSupportedAsync(Action<string> log, CancellationToken cancellationToken)
        {
            onProbe();
            return Task.CompletedTask;
        }

        public PackageRuntimeMetadata ValidatePackageRuntime(
            HostOptions options,
            SessionRuntime sessionRuntime) =>
            throw new NotSupportedException();

        public ISessionLockHandle AcquireLifecycleLock(SessionRuntime sessionRuntime) =>
            throw new NotSupportedException();

        public Task<TeardownResult> TeardownAsync(
            HostOptions options,
            SessionRuntime sessionRuntime,
            Action<string> log,
            bool lockAlreadyHeld,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public IInstallationStateCleaner CreateStateCleaner(SessionRuntime sessionRuntime) =>
            throw new NotSupportedException();

        public Task<GatewayPersistenceInstallResult> InstallRecoveryAsync(
            Action<string> log,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<GatewayPersistenceStatus> GetRecoveryStatusAsync(
            Action<string> log,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class RecordingCleaner : IInstallationStateCleaner
    {
        public bool Cleared { get; private set; }

        public Exception? Exception { get; set; }

        public Action? Cleanup { get; set; }

        public void Clear()
        {
            if (Exception is not null)
            {
                throw Exception;
            }

            Cleared = true;
            Cleanup?.Invoke();
        }

    }

    private sealed class RecordingLockHandle : ISessionLockHandle
    {
        public void Dispose()
        {
        }
    }
}

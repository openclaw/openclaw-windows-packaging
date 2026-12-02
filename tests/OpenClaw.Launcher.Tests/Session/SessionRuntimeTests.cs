using OpenClaw.Launcher.Mxc;
using OpenClaw.Launcher.Session;
using OpenClaw.SessionProtocol;

namespace OpenClaw.Launcher.Tests.Session;

public sealed class SessionRuntimeTests : IDisposable
{
    private readonly string _root = TestDirectory.Create();

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void StatusDoesNotRequireTheMxcRuntimeToBeInstalled()
    {
        bool runtimeLocated = false;

        SessionRuntime host = SessionRuntime.Create(
            HostPaths.ForRoot(_root, "OpenClaw.Gateway_abc123"),
            () =>
            {
                runtimeLocated = true;
                throw new InvalidOperationException("no runtime here");
            },
            _root,
            _ => { });

        SessionStatus status = host.Coordinator.GetRecordedStatus();

        Assert.Equal(SessionAvailability.None, status.Availability);

        // A read-only status query must never be turned into a runtime
        // availability failure; the recorded state is what the user asked for.
        Assert.False(runtimeLocated);
    }

    [Fact]
    public void UnpackagedExecutionIsRefusedWithAnExplicitReason()
    {
        SessionCapabilityUnavailableException failure =
            Assert.Throws<SessionCapabilityUnavailableException>(
            () => SessionRuntime.Create(
                HostPaths.ForRoot(_root, packageFamilyName: null),
                () => throw new InvalidOperationException("not reached"),
                _root,
                _ => { }));

        Assert.Contains("installed package", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RequireSetupRefusesAnUnmarkedInstallationWithoutContactingMxc()
    {
        var backend = new FakeMxcSessionClient();
        SessionRuntime host = SessionRuntime.Create(
            HostPaths.ForRoot(_root, "OpenClaw.Gateway_abc123"),
            () => throw new InvalidOperationException("not reached"),
            _root,
            _ => { },
            backend);

        SessionException failure = Assert.Throws<SessionException>(
            host.RequireSetup);

        Assert.Contains("clawctl setup", failure.Message, StringComparison.Ordinal);
        Assert.Empty(backend.Calls);
    }

    [Fact]
    public async Task CompletedSetupAuthorizesTheRecordedSessionAndAgentRuntime()
    {
        var backend = new FakeMxcSessionClient();
        SessionRuntime host = SessionRuntime.Create(
            HostPaths.ForRoot(_root, "OpenClaw.Gateway_abc123"),
            () => throw new InvalidOperationException("not reached"),
            _root,
            _ => { },
            backend);
        SessionRecord session = await host.Coordinator.EnsureStartedAsync(CancellationToken.None);

        host.CompleteSetup(
            session,
            new OpenClaw.SessionProtocol.SessionRuntimeInstallResult
            {
                ExecutablePath = @"C:\Users\agent_1\AppData\Local\OpenClawGatewayMSIX\agent-node\node.exe",
                Version = "24.20.0",
                ArchiveName = "node-v24.20.0-win-x64.zip"
            },
            startupEnabled: true);

        Assert.Equal(session.SandboxId, host.RequireSetup().SandboxId);
        Assert.Equal(
            @"C:\Users\agent_1\AppData\Local\OpenClawGatewayMSIX\agent-node\node.exe",
            host.RequireAgentNodePath(
                @"C:\package\runtime\node-v24.20.0-win-x64.zip"));
    }

    [Fact]
    public async Task SameVersionWrongArchitectureIsRejected()
    {
        var backend = new FakeMxcSessionClient();
        SessionRuntime host = SessionRuntime.Create(
            HostPaths.ForRoot(_root, "OpenClaw.Gateway_abc123"),
            () => throw new InvalidOperationException("not reached"),
            _root,
            _ => { },
            backend);
        SessionRecord session = await host.Coordinator.EnsureStartedAsync(
            CancellationToken.None);

        host.CompleteSetup(
            session,
            new OpenClaw.SessionProtocol.SessionRuntimeInstallResult
            {
                ExecutablePath = @"C:\Users\agent_1\AppData\Local\OpenClawGatewayMSIX\agent-node\node.exe",
                Version = "24.20.0",
                ArchiveName = "node-v24.20.0-win-x64.zip"
            },
            startupEnabled: true);

        SessionException failure = Assert.Throws<SessionException>(() =>
            host.RequireAgentNodePath(
                @"C:\package\runtime\node-v24.20.0-win-arm64.zip"));

        Assert.Contains("does not match", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheGuestHelperIsResolvedPerArchitectureBesideTheMxcRuntime()
    {
        string helperPath = SessionRuntime.ResolveHelperPath(@"C:\package");

        Assert.StartsWith(
            Path.Combine(@"C:\package", SessionRuntime.HelperDirectoryName),
            helperPath,
            StringComparison.Ordinal);
        Assert.EndsWith(SessionRuntime.HelperFileName, helperPath, StringComparison.Ordinal);
        Assert.Contains(
            MxcRuntimeLocator.CurrentArchitectureName(),
            helperPath,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpdatedPackagePreparesArtifactsWithoutReprovisioningOrChangingStartupIntent(bool failInstall)
    {
        string package = Path.Combine(_root, "updated-package");
        string workspace = Path.Combine(_root, "workspace");
        Directory.CreateDirectory(workspace);
        string helper = SessionRuntime.ResolveHelperPath(package);
        Directory.CreateDirectory(Path.GetDirectoryName(helper)!);
        File.WriteAllText(helper, "updated helper");
        string application = Path.Combine(package, "app");
        Directory.CreateDirectory(application);
        File.WriteAllText(Path.Combine(application, "openclaw.mjs"), "// fixture");
        string archive = Path.Combine(package, "node-v24.20.0-win-x64.zip");
        File.WriteAllText(archive, "fixture archive");
        var options = new HostOptions(application, archive, []);
        var backend = new FakeMxcSessionClient
        {
            Metadata = new MxcProvisionMetadata("agent", "S-1-5-21-1", workspace)
        };
        SessionRuntime host = SessionRuntime.Create(
            HostPaths.ForRoot(Path.Combine(_root, "state"), "OpenClaw.Gateway_abc123"),
            () => throw new InvalidOperationException("not reached"), package, _ => { }, backend);
        SessionRecord session = await host.Coordinator.EnsureStartedAsync(CancellationToken.None);
        host.CompleteSetup(session, new SessionRuntimeInstallResult
        {
            ExecutablePath = @"C:\agent\old-node.exe",
            Version = "22.0.0",
            ArchiveName = "node-v22.0.0-win-x64.zip",
            NativeRootPath = @"C:\agent\old-native"
        }, startupEnabled: false, @"C:\old-package\app");
        SetupRecord before = host.SetupState.Read(host.ApplicationId).Record!;
        backend.ExecuteBehavior = _ =>
        {
            Assert.Equal(SetupPhase.Ready, host.SetupState.Read(host.ApplicationId).Record!.Phase);
            Assert.Equal("updated helper", File.ReadAllText(host.RequireStagedHelper(session)));
            string requestPath = Assert.Single(Directory.GetFiles(workspace, "runtime-*.json"));
            SessionRuntimeInstallRequest request = SessionRuntimeProtocol.ReadRequest(File.ReadAllText(requestPath));
            Assert.Equal(application, request.ApplicationDirectory);
            Assert.Equal(archive, request.ArchivePath);
            File.WriteAllText(SessionLaunchProtocol.ResultPathFor(requestPath),
                SessionRuntimeProtocol.SerializeResult(new SessionRuntimeInstallResult
                {
                    RequestId = request.RequestId,
                    ExecutablePath = @"C:\agent\new-node.exe",
                    Version = "24.20.0",
                    ArchiveName = Path.GetFileName(archive),
                    NativeRootPath = @"C:\agent\new-native",
                    Error = failInstall ? "fixture extraction failed" : null
                }));
            return Task.FromResult(new MxcExecutionResult(0, "", ""));
        };

        if (failInstall)
        {
            await Assert.ThrowsAsync<SessionException>(() => host.StartForExecutionAsync(options, CancellationToken.None));
            Assert.Equal(before, host.SetupState.Read(host.ApplicationId).Record);
        }
        else
        {
            SessionRecord started = await host.StartForExecutionAsync(options, CancellationToken.None);
            Assert.Equal(session.SandboxId, started.SandboxId);
            Assert.Equal(session.Generation, started.Generation);
            SetupRecord after = host.SetupState.Read(host.ApplicationId).Record!;
            Assert.Equal(before.CompletedUtc, after.CompletedUtc);
            Assert.False(after.StartupEnabled);
            Assert.Equal(before.SandboxId, after.SandboxId);
            Assert.Equal(SetupPhase.Ready, after.Phase);
            Assert.Equal(application, after.PreparedApplicationDirectory);
            Assert.Equal(@"C:\agent\new-node.exe", host.RequireAgentNodePath(archive));
            Assert.Equal(@"C:\agent\new-native", host.GetAgentNativeRoot());
            _ = await host.StartForExecutionAsync(options, CancellationToken.None);
            Assert.Single(backend.Calls, call => call.StartsWith("execute:", StringComparison.Ordinal));
        }
        Assert.Single(backend.Calls, call => call == "provision");
        Assert.DoesNotContain(backend.Calls, call => call.StartsWith("stop:", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(true, " ")]
    [InlineData(false, null)]
    [InlineData(false, " ")]
    public async Task ArtifactPreparationNeverRepairsIncompleteRuntimeRecords(bool missingPath, string? value)
    {
        string package = Path.Combine(_root, "package");
        string workspace = Path.Combine(_root, "workspace");
        Directory.CreateDirectory(workspace);
        string helper = SessionRuntime.ResolveHelperPath(package);
        Directory.CreateDirectory(Path.GetDirectoryName(helper)!);
        File.WriteAllText(helper, "fixture helper");
        string application = Path.Combine(package, "app");
        Directory.CreateDirectory(application);
        File.WriteAllText(Path.Combine(application, "openclaw.mjs"), "// fixture");
        string archive = Path.Combine(package,
            $"node-v24.20.0-win-{MxcRuntimeLocator.CurrentArchitectureName()}.zip");
        File.WriteAllText(archive, "fixture archive");
        var backend = new FakeMxcSessionClient
        {
            Metadata = new MxcProvisionMetadata("agent", "S-1-5-21-1", workspace)
        };
        SessionRuntime host = SessionRuntime.Create(
            HostPaths.ForRoot(Path.Combine(_root, "state"), "OpenClaw.Gateway_abc123"),
            () => throw new InvalidOperationException("not reached"), package, _ => { }, backend);
        SessionRecord session = await host.Coordinator.EnsureStartedAsync(CancellationToken.None);
        host.CompleteSetup(session, new SessionRuntimeInstallResult
        {
            ExecutablePath = @"C:\agent\node.exe",
            Version = "24.20.0",
            ArchiveName = Path.GetFileName(archive)
        }, startupEnabled: false, application);
        SetupRecord complete = host.SetupState.Read(host.ApplicationId).Record!;
        host.SetupState.Write(missingPath
            ? complete with { AgentNodePath = value }
            : complete with { AgentNodeArchive = value });
        string before = File.ReadAllText(host.Paths.SetupStatePath);
        backend.ExecuteBehavior = _ =>
        {
            string requestPath = Assert.Single(Directory.GetFiles(workspace, "runtime-*.json"));
            SessionRuntimeInstallRequest request = SessionRuntimeProtocol.ReadRequest(File.ReadAllText(requestPath));
            File.WriteAllText(SessionLaunchProtocol.ResultPathFor(requestPath),
                SessionRuntimeProtocol.SerializeResult(new SessionRuntimeInstallResult
                {
                    RequestId = request.RequestId,
                    ExecutablePath = @"C:\agent\node.exe",
                    Version = "24.20.0",
                    ArchiveName = Path.GetFileName(archive)
                }));
            return Task.FromResult(new MxcExecutionResult(0, "", ""));
        };

        Exception? failure = await Record.ExceptionAsync(() => host.StartForExecutionAsync(
            new HostOptions(application, archive, ["--version"]), CancellationToken.None));

        Assert.Equal(before, File.ReadAllText(host.Paths.SetupStatePath));
        Assert.Contains("clawctl setup", Assert.IsType<SessionException>(failure).Message, StringComparison.Ordinal);
        Assert.False(File.Exists(SessionHelperStager.ResolveStagedPath(workspace)));
        Assert.DoesNotContain(backend.Calls, call => call.StartsWith("execute:", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ArtifactPreparationNeverRepairsDegradedSetup(bool tearingDown)
    {
        var backend = new FakeMxcSessionClient();
        SessionRuntime host = SessionRuntime.Create(
            HostPaths.ForRoot(_root, "OpenClaw.Gateway_abc123"),
            () => throw new InvalidOperationException("not reached"), _root, _ => { }, backend);
        host.SetupState.Write(new SetupRecord
        {
            ApplicationId = host.ApplicationId,
            Phase = tearingDown ? SetupPhase.TearingDown : SetupPhase.Preparing
        });
        string before = File.ReadAllText(host.Paths.SetupStatePath);

        await Assert.ThrowsAsync<SessionException>(() => host.StartForExecutionAsync(
            new HostOptions(null, null, []), CancellationToken.None));

        Assert.Empty(backend.Calls);
        Assert.Equal(before, File.ReadAllText(host.Paths.SetupStatePath));
    }
}

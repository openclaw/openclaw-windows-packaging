using OpenClaw.Launcher.Mxc;
using OpenClaw.Launcher.Gateway;
using OpenClaw.SessionProtocol;

namespace OpenClaw.Launcher.Session;

/// <summary>
/// Assembles the session stack from the running installation.
/// </summary>
/// <remarks>
/// Composition lives here rather than in <c>Program</c> so both the agent and
/// control entry points build the same coordinator, over the same state root
/// and the same lifecycle lock, for the same package identity.
/// </remarks>
internal sealed class SessionRuntime
{
    /// <summary>
    /// Directory under the application base holding the guest helper, staged
    /// per architecture exactly like the MXC runtime.
    /// </summary>
    public const string HelperDirectoryName = "session-host";

    public const string HelperFileName = "openclaw-session-host.exe";

    private SessionRuntime(
        SessionCoordinator coordinator,
        SessionExecutor executor,
        IMxcSessionClient backend,
        string helperPath,
        string applicationId,
        HostPaths paths,
        SetupStateStore setupState,
        GatewayStateStore gatewayState,
        ISessionLock lifecycleLock,
        Func<bool?> isInteractiveLogon)
    {
        Coordinator = coordinator;
        Executor = executor;
        Backend = backend;
        HelperPath = helperPath;
        ApplicationId = applicationId;
        Paths = paths;
        SetupState = setupState;
        GatewayState = gatewayState;
        LifecycleLock = lifecycleLock;
        _isInteractiveLogon = isInteractiveLogon;
    }

    private readonly Func<bool?> _isInteractiveLogon;

    public SessionCoordinator Coordinator { get; }

    public SessionExecutor Executor { get; }

    /// <summary>
    /// The one backend instance this process uses, so the gateway and ordinary
    /// invocations cannot end up talking to differently configured clients.
    /// </summary>
    public IMxcSessionClient Backend { get; }

    public string HelperPath { get; }

    public string ApplicationId { get; }

    public HostPaths Paths { get; }

    public SetupStateStore SetupState { get; }

    public GatewayStateStore GatewayState { get; }

    public ISessionLock LifecycleLock { get; }

    public ISessionLockHandle AcquireLifecycleLock() =>
        LifecycleLock.TryAcquire(SessionCoordinator.DefaultLockTimeout)
            ?? throw new SessionBusyException(SessionCoordinator.DefaultLockTimeout);

    public async Task<SessionRecord> StartForExecutionAsync(
        HostOptions options,
        CancellationToken cancellationToken)
    {
        using ISessionLockHandle handle = AcquireLifecycleLock();
        RequireSetup();
        try
        {
            SessionRecord record = await Coordinator.StartRecordedAsync(cancellationToken).ConfigureAwait(false);
            await PrepareArtifactsUnderLockAsync(record, options, cancellationToken).ConfigureAwait(false);
            return record;
        }
        catch (MxcException exception) when (exception.Code == MxcErrorCode.RuntimeUnavailable)
        {
            if (IsActivationAccessDenied(exception) && _isInteractiveLogon() == false)
            {
                throw SessionSupportPolicy.NonInteractiveLogon(exception);
            }

            throw new SessionCapabilityUnavailableException(exception.Message, exception);
        }
    }

    internal async Task PrepareArtifactsUnderLockAsync(
        SessionRecord record,
        HostOptions options,
        CancellationToken cancellationToken)
    {
        SessionRecord configured = RequireSetup();
        if (!string.Equals(record.SandboxId, configured.SandboxId, StringComparison.Ordinal) ||
            !string.Equals(record.Generation, configured.Generation, StringComparison.Ordinal))
        {
            throw new SessionException("The session changed before package artifacts could be prepared.");
        }

        string application = options.RequirePackagedApplicationDirectory();
        string archive = options.RequirePackagedNodeArchivePath();
        SetupRecord setup = SetupState.Read(ApplicationId).Record
            ?? throw new SessionException("The setup record changed before package artifacts could be prepared.");
        if (string.IsNullOrWhiteSpace(setup.AgentNodePath) || string.IsNullOrWhiteSpace(setup.AgentNodeArchive))
        {
            throw new SessionException("The isolated session runtime record is incomplete. Run `clawctl setup` again.");
        }

        string helper = StageHelper(record);
        if (string.Equals(setup.PreparedApplicationDirectory, application, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(setup.AgentNodeArchive, Path.GetFileName(archive), StringComparison.Ordinal))
        {
            return;
        }

        // Only package-owned artifacts change. In particular, an update must
        // not run setup, replace the provision, or re-enable disabled startup.
        SessionRuntimeInstallResult installed = await Executor.InstallRuntimeAsync(
            record, helper, archive, application, cancellationToken).ConfigureAwait(false);
        SetupState.Write(setup with
        {
            AgentNodePath = installed.ExecutablePath,
            AgentNodeVersion = installed.Version,
            AgentNodeArchive = installed.ArchiveName,
            AgentNativeRoot = installed.NativeRootPath,
            PreparedApplicationDirectory = application
        });
    }

    private const string AccessDeniedNativeCode = "0x80070005";

    private static bool IsActivationAccessDenied(MxcException exception) =>
        string.Equals(exception.NativeCode, AccessDeniedNativeCode, StringComparison.OrdinalIgnoreCase);

    public string StageHelper(SessionRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return SessionHelperStager.Stage(
            HelperPath,
            RequireWorkspace(record));
    }

    public string RequireStagedHelper(SessionRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return SessionHelperStager.RequireStaged(
            HelperPath,
            RequireWorkspace(record));
    }

    public static SessionRuntime Create(Action<string> log) =>
        Create(
            HostPaths.Create(),
            MxcRuntimeLocator.Locate,
            AppContext.BaseDirectory,
            log);

    internal static SessionRuntime Create(
        HostPaths paths,
        Func<MxcRuntimeLocation> locateRuntime,
        string baseDirectory,
        Action<string> log,
        IMxcSessionClient? backend = null,
        ISessionLock? lifecycleLock = null,
        Func<bool?>? isInteractiveLogon = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(log);

        if (paths.PackageFamilyName is null)
        {
            throw new SessionCapabilityUnavailableException(
                "OpenClaw is not running from its installed package, so it " +
                "has no identity to provision an isolated session with.");
        }

        string applicationId =
            PackageIdentity.ToApplicationId(paths.PackageFamilyName);
        IMxcSessionClient client = backend ?? new LazyMxcSessionClient(
            () => new MxcSdkSessionClient(locateRuntime(), log: log));

        var coordinator = new SessionCoordinator(
            client,
            new SessionStateStore(paths.SessionStatePath),
            new NamedSessionLock(paths.SessionStatePath),
            applicationId,
            log);

        return new SessionRuntime(
            coordinator,
            new SessionExecutor(
                client,
                log,
                isCurrentRecord: record => IsCurrentSessionRecord(coordinator, record)),
            client,
            ResolveHelperPath(baseDirectory),
            applicationId,
            paths,
            new SetupStateStore(paths.SetupStatePath),
            new GatewayStateStore(paths.GatewayStatePath),
            lifecycleLock ??
                new NamedSessionLock(paths.SessionStatePath + "_Installation"),
            isInteractiveLogon ?? WindowsLogon.IsInteractive);

    }

    public bool IsCurrentSessionRecord(SessionRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return IsCurrentSessionRecord(Coordinator, record);
    }

    private static bool IsCurrentSessionRecord(
        SessionCoordinator coordinator,
        SessionRecord record)
    {
        SessionStatus status = coordinator.GetRecordedStatus();
        return status.Record is not null &&
            string.Equals(status.Record.SandboxId, record.SandboxId, StringComparison.Ordinal) &&
            string.Equals(status.Record.Generation, record.Generation, StringComparison.Ordinal);
    }

    /// <summary>
    /// Requires both the explicit setup marker and the owned session record.
    /// </summary>
    /// <remarks>
    /// This is read-only. Starting the session remains a separate operation so
    /// a race with teardown cannot turn a stale marker into a new provision.
    /// </remarks>
    public SessionRecord RequireSetup()
    {
        SetupStateResult setup = SetupState.Read(ApplicationId);
        if (setup.Record is null)
        {
            throw new SessionException(
                setup.Fault == SetupStateFault.Missing
                    ? "OpenClaw has not been set up. Run `clawctl setup` first."
                    : setup.Detail!);
        }

        SessionStatus session = Coordinator.GetRecordedStatus();
        if (session.Fault == SessionStateFault.Missing &&
            SessionCoordinator.MayLocateProvision(setup))
        {
            throw new UnownedSetupEvidenceException(SetupState.FilePath);
        }

        if (setup.Record.Phase != SetupPhase.Ready)
        {
            throw new SessionException(
                setup.Record.Phase == SetupPhase.TearingDown
                    ? "OpenClaw teardown is incomplete. Run `clawctl teardown` again."
                    : "OpenClaw setup is incomplete. Run `clawctl setup` again.");
        }

        if (session.Record is null)
        {
            throw new SessionException(
                session.Detail is null
                    ? "OpenClaw setup is incomplete because its isolated session is " +
                      "not recorded. Run `clawctl setup` again."
                    : $"{session.Detail} Run `clawctl setup` again.");
        }

        if (setup.Record.SandboxId is { } sandboxId &&
            !string.Equals(sandboxId, session.Record.SandboxId, StringComparison.Ordinal))
        {
            throw new SessionException(
                "The setup marker names a different session. Run `clawctl setup` again.");
        }

        return session.Record;
    }

    /// <summary>
    /// Returns the Node.js executable extracted by the agent for the currently
    /// packaged runtime.
    /// </summary>
    public string RequireAgentNodePath(string packagedArchivePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packagedArchivePath);

        SetupStateResult setup = SetupState.Read(ApplicationId);
        SetupRecord? record = setup.Record;
        if (record?.AgentNodePath is not { Length: > 0 } executablePath ||
            !string.Equals(
                record.AgentNodeArchive,
                Path.GetFileName(packagedArchivePath),
                StringComparison.Ordinal))
        {
            throw new SessionException(
                "The isolated session runtime does not match this package. " +
                "Run `clawctl setup` again.");
        }

        return executablePath;
    }

    /// <summary>
    /// Returns the agent-owned root holding the mirrored native dependency
    /// packages, or <see langword="null"/> when setup staged none.
    /// </summary>
    /// <remarks>
    /// Absence is not an error: an application without native dependencies
    /// stages nothing, and the redirect is simply not applied.
    /// </remarks>
    public string? GetAgentNativeRoot() =>
        SetupState.Read(ApplicationId).Record?.AgentNativeRoot;

    /// <summary>Records a completed guest runtime installation.</summary>
    public void CompleteSetup(
        SessionRecord session,
        SessionRuntimeInstallResult runtime,
        bool startupEnabled,
        string? applicationDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(runtime);

        SetupState.Write(new SetupRecord
        {
            ApplicationId = ApplicationId,
            SandboxId = session.SandboxId,
            Phase = SetupPhase.Ready,
            StartupEnabled = startupEnabled,
            CompletedUtc = DateTimeOffset.UtcNow,
            AgentNodePath = runtime.ExecutablePath,
            AgentNodeVersion = runtime.Version,
            AgentNodeArchive = runtime.ArchiveName,
            AgentNativeRoot = runtime.NativeRootPath,
            PreparedApplicationDirectory = applicationDirectory
        });
    }

    internal static string ResolveHelperPath(string baseDirectory) =>
        Path.GetFullPath(
            Path.Combine(
                baseDirectory,
                HelperDirectoryName,
                MxcRuntimeLocator.CurrentArchitectureName(),
                HelperFileName));

    private static string RequireWorkspace(SessionRecord record) =>
        string.IsNullOrWhiteSpace(record.WorkspacePath)
            ? throw new SessionException(
                "The recorded session has no shared workspace, so the session " +
                "helper cannot be staged.")
            : record.WorkspacePath;
}

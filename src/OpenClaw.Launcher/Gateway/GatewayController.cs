using System.Globalization;
using OpenClaw.Launcher.Session;
using OpenClaw.SessionProtocol;

namespace OpenClaw.Launcher.Gateway;

/// <summary>What the gateway is actually doing, as opposed to what was recorded.</summary>
internal enum GatewayState
{
    /// <summary>No gateway has been started by this installation.</summary>
    NotStarted,

    /// <summary>A live, identity-matched gateway is serving.</summary>
    Running,

    /// <summary>
    /// A gateway was recorded but is no longer running. Stopping the session
    /// terminates detached work silently, so this is an ordinary outcome rather
    /// than a fault.
    /// </summary>
    Stopped,

    /// <summary>
    /// The recorded process is alive but has a conflicting listener or no
    /// longer serves a previously recorded listener.
    /// </summary>
    Unhealthy,

    /// <summary>
    /// Liveness could not be established. Reported as unknown rather than
    /// guessed: treating it as stopped would invite starting a second gateway
    /// beside a healthy one.
    /// </summary>
    Unknown,

    /// <summary>An owned supervised launch was accepted but has no listener yet.</summary>
    Starting,
}

internal sealed record GatewayStatusReport(
    GatewayState State,
    GatewayRecord? Record,
    string Message,
    string? Detail = null,
    string? SandboxId = null,
    string? AgentUserSid = null,
    IReadOnlyList<SessionOwnedListener>? OwnedListeners = null,
    SessionGatewayMaintenance? Maintenance = null,
    string? InspectionReason = null);

internal sealed record GatewayStartResult(
    GatewayState State,
    GatewayRecord Record,
    bool AlreadyRunning,
    string Message,
    bool Created = false,
    SessionGatewayMaintenance? Maintenance = null);

internal sealed record GatewayStopResult(
    bool Stopped, string Message, string? Detail = null, bool Succeeded = true,
    string? AttemptId = null, string? Refusal = null);

internal sealed record GatewayRestartResult(
    GatewayStopResult Stop,
    GatewayStartResult? Start);

/// <summary>
/// Owns this installation's background gateway.
/// </summary>
/// <remarks>
/// Nothing here infers liveness from the record. The record says what was
/// started; only an inspection inside the session says what is running.
/// </remarks>
internal sealed class GatewayController
{
    private const string FailedStartupGuidance =
        "Run `clawctl collect-logs` to capture the gateway log. " +
        "If it requests Doctor repair, run `clawctl gateway-service repair --yes` to back up state before repair.";

    /// <summary>
    /// How long a start waits for the gateway to bind before reporting that it
    /// is still coming up. Long enough for a cold Node.js start inside the
    /// sandbox, short enough that a wedged launch does not hold the terminal.
    /// </summary>
    internal static readonly TimeSpan ListenerWaitBudget = TimeSpan.FromSeconds(90);

    /// <summary>
    /// Gap between listener checks. Each check is an IPC round trip into the
    /// session, so this trades responsiveness against load on the helper.
    /// </summary>
    internal static readonly TimeSpan ListenerPollInterval = TimeSpan.FromMilliseconds(500);

    private readonly SessionCoordinator _sessions;
    private readonly ISessionGatewayClient _client;
    private readonly GatewayStateStore _store;
    private readonly Func<CancellationToken, Task<GatewayStartRequest>> _startRequestFactory;
    private readonly Func<SessionRecord> _requireSetup;
    private readonly Action<SessionRecord> _stageHelper;
    private readonly Func<SessionRecord, CancellationToken, Task>? _prepareArtifacts;
    private readonly ISessionLock _lifecycleLock;
    private readonly Action<string> _log;
    private readonly TimeProvider _clock;
    private readonly Func<SessionRecord, CancellationToken, Task> _requireNoPendingActivation;

    public GatewayController(
        SessionCoordinator sessions,
        ISessionGatewayClient client,
        GatewayStateStore store,
        Func<CancellationToken, Task<GatewayStartRequest>> startRequestFactory,
        Action<string> log,
        Func<SessionRecord> requireSetup,
        ISessionLock lifecycleLock,
        Action<SessionRecord> stageHelper,
        Func<SessionRecord, CancellationToken, Task> requireNoPendingActivation,
        TimeProvider? clock = null,
        Func<SessionRecord, CancellationToken, Task>? prepareArtifacts = null)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(startRequestFactory);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(stageHelper);
        ArgumentNullException.ThrowIfNull(requireNoPendingActivation);

        _sessions = sessions;
        _client = client;
        _store = store;
        _startRequestFactory = startRequestFactory;
        _requireSetup = requireSetup;
        _stageHelper = stageHelper;
        _lifecycleLock = lifecycleLock;
        _log = log;
        _clock = clock ?? TimeProvider.System;
        _prepareArtifacts = prepareArtifacts;
        _requireNoPendingActivation = requireNoPendingActivation;
    }

    /// <summary>
    /// Reports the gateway without starting one, provisioning a session, or
    /// writing any state.
    /// </summary>
    /// <remarks>
    /// An inspection that runs records only its duration and resulting state in
    /// the diagnostic log, or, when it throws, including on cancellation, its
    /// duration and exception type before the exception propagates unchanged.
    /// A report decided without inspecting records nothing.
    /// </remarks>
    public async Task<GatewayStatusReport> GetStatusAsync(
        string helperPath,
        CancellationToken cancellationToken)
    {
        GatewayStateResult state = _store.Read();
        if (state.Record is null)
        {
            return state.Fault == GatewayStateFault.Missing
                ? new GatewayStatusReport(
                    GatewayState.NotStarted,
                    null,
                    "No gateway has been started.")
                : new GatewayStatusReport(
                    GatewayState.Unknown,
                    null,
                    "The gateway record could not be used.",
                    state.Detail);
        }

        if (state.Record.LaunchPending && state.Record.AttemptId is null)
        {
            return new GatewayStatusReport(GatewayState.Unknown, state.Record,
                "A previous gateway launch has not been confirmed.",
                "Do not start a replacement. Inspect diagnostics; `clawctl teardown` removes the owned session.");
        }

        SessionStatus session = _sessions.GetRecordedStatus();
        if (session.Record is null)
        {
            // The gateway cannot outlive the session it runs in, but saying so
            // is still a claim about state we have not observed.
            return new GatewayStatusReport(
                GatewayState.Unknown,
                state.Record,
                "The gateway's session is no longer recorded.",
                session.Detail);
        }

        if (!string.Equals(session.Record.SandboxId, state.Record.SandboxId, StringComparison.Ordinal))
        {
            return new GatewayStatusReport(GatewayState.Unknown, state.Record,
                "The gateway record belongs to a different session.",
                "Run `clawctl teardown` to reconcile the owned installation.");
        }

        long inspectionStarted = _clock.GetTimestamp();
        GatewayStatusReport report;
        try
        {
            SessionInspectResult inspection = await _client.InspectAsync(
                session.Record, state.Record, helperPath, cancellationToken).ConfigureAwait(false);
            report = Describe(state.Record, inspection);
            if (report.State == GatewayState.Running)
            {
                report = report with
                {
                    SandboxId = session.Record.SandboxId,
                    AgentUserSid = session.Record.AgentUserSid,
                    OwnedListeners = inspection.OwnedListeners
                };
            }
        }
        catch (Exception exception) when (IsInspectionFailure(exception))
        {
            _log($"Gateway inspection failed: {DiagnosticFailure.Describe(exception)}");
            report = new(GatewayState.Unknown, state.Record, "The gateway's state could not be established.",
                exception.Message, InspectionReason: exception is StagedSessionHelperMissingException
                    ? StagedSessionHelperMissingException.Reason : null);
        }
        catch (Exception exception)
        {
            // Inspection failures are reported as Unknown above, so
            // only cancellation and unexpected failures reach here. The type
            // alone is recorded; a message can carry guest detail.
            _log(string.Create(
                CultureInfo.InvariantCulture,
                $"Gateway inspection failed after {ElapsedMilliseconds()} ms ({exception.GetType().Name})."));
            throw;
        }

        _log(string.Create(
            CultureInfo.InvariantCulture,
            $"Gateway inspection finished in {ElapsedMilliseconds()} ms: {report.State}."));
        return report;

        long ElapsedMilliseconds() =>
            (long)_clock.GetElapsedTime(inspectionStarted).TotalMilliseconds;
    }

    /// <summary>
    /// Starts the gateway only in a previously configured session.
    /// </summary>
    /// <remarks>
    /// Waits for the listener rather than returning the moment the process
    /// exists. A process without a listener is not a usable gateway, and
    /// telling the user to go and run the status command themselves is the
    /// tool asking them to finish its job.
    /// </remarks>
    public async Task<GatewayStartResult> StartAsync(
        string helperPath,
        CancellationToken cancellationToken,
        IProgress<GatewayStartProgress>? progress = null,
        Action<GatewayStartResult>? onRunningUnderLock = null,
        string? attemptId = null)
    {
        using ISessionLockHandle handle = AcquireLock();
        return await StartWithLockAlreadyHeldAsync(
            helperPath,
            cancellationToken,
            progress,
            onRunningUnderLock,
            attemptId).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts without reacquiring the lifecycle lock so a caller can make a
    /// related state decision and the launch one atomic transition.
    /// </summary>
    /// <remarks>The caller must hold this controller's lifecycle lock.</remarks>
    internal async Task<GatewayStartResult> StartWithLockAlreadyHeldAsync(
        string helperPath,
        CancellationToken cancellationToken,
        IProgress<GatewayStartProgress>? progress = null,
        Action<GatewayStartResult>? onRunningUnderLock = null,
        string? attemptId = null)
    {
        GatewayStartResult result = await StartUnderLockAsync(
            helperPath,
            cancellationToken,
            progress,
            attemptId: attemptId)
            .ConfigureAwait(false);
        if (result.State == GatewayState.Running || result.AlreadyRunning)
        {
            onRunningUnderLock?.Invoke(result);
        }

        return result;
    }

    private async Task<GatewayStartResult> StartUnderLockAsync(
        string helperPath,
        CancellationToken cancellationToken,
        IProgress<GatewayStartProgress>? progress,
        bool? autostartDisabledOverride = null,
        string? attemptId = null)
    {
        if (attemptId is not null && !GatewayLaunchAttempt.IsValid(attemptId))
        {
            throw new ArgumentException("The launch attempt must be a nonempty lowercase GUID in N format.", nameof(attemptId));
        }
        SessionRecord configured = _requireSetup();
        GatewayStateResult existing = _store.Read();
        if (existing.Record is null && existing.Fault != GatewayStateFault.Missing)
        {
            throw new SessionException($"The gateway record could not be used: {existing.Detail}");
        }
        if (existing.Record is not null &&
            !string.Equals(existing.Record.SandboxId, configured.SandboxId, StringComparison.Ordinal))
        {
            throw new SessionException("The gateway record belongs to a different session.");
        }
        if (existing.Record is { LaunchPending: true, AttemptId: null })
        {
            throw new SessionException(
                "A previous gateway launch was not confirmed. The launch intent was retained; " +
                "do not start a replacement. Inspect diagnostics or run `clawctl teardown --force` " +
                "to recover the owned session.");
        }

        SessionRecord session = await PrepareSessionUnderLockAsync(progress, cancellationToken)
            .ConfigureAwait(false);
        return await StartPreparedUnderLockAsync(
            session, existing.Record, helperPath, cancellationToken, progress,
            autostartDisabledOverride, attemptId).ConfigureAwait(false);
    }

    private async Task<SessionRecord> PrepareSessionUnderLockAsync(
        IProgress<GatewayStartProgress>? progress,
        CancellationToken cancellationToken)
    {
        progress?.Report(GatewayStartProgress.Initial);
        SessionRecord session = await _sessions
            .StartRecordedAsync(cancellationToken)
            .ConfigureAwait(false);

        // Package updates select a new helper version. Prepare it before
        // inspecting a retained gateway; status must never stage files.
        _stageHelper(session);
        return session;
    }

    private async Task<GatewayStartResult> StartPreparedUnderLockAsync(
        SessionRecord session,
        GatewayRecord? existing,
        string helperPath,
        CancellationToken cancellationToken,
        IProgress<GatewayStartProgress>? progress,
        bool? autostartDisabledOverride = null,
        string? attemptId = null,
        GatewayStartRequest? preparedRequest = null)
    {
        if (existing is not null)
        {
            SessionInspectResult inspection = await InspectAsync(
                session,
                existing,
                helperPath,
                cancellationToken).ConfigureAwait(false);

            GatewayStatusReport retained = Describe(existing, inspection);
            if (retained.State is GatewayState.Running or GatewayState.Starting ||
                (existing.LaunchPending && retained.State != GatewayState.Stopped) ||
                (existing.AttemptId == attemptId && attemptId is not null))
            {
                _log($"Adopting the recorded gateway launch: {retained.State}.");
                Report(
                    progress,
                    GatewayStartStage.AlreadyRunning,
                    retained.Message);
                return new GatewayStartResult(
                    retained.State,
                    retained.Record!,
                    AlreadyRunning: retained.State == GatewayState.Running,
                    retained.Message,
                    Maintenance: retained.Maintenance);
            }

            if (inspection.Error is not null)
            {
                // Starting a second gateway beside one we merely failed to
                // observe would leave two processes contending for one port.
                throw new SessionException(
                    "The gateway's state could not be established, so a new " +
                    $"one was not started: {inspection.Error}");
            }

            if (inspection.ProcessFound && inspection.StartTimeMatches)
            {
                throw new SessionException(
                    "The owned gateway is alive but not serving. Inspect its log or run " +
                    "`clawctl gateway-service stop` before starting another.");
            }

            if (existing.LaunchPending)
            {
                // The guest established that the pending process either exited
                // or its identifier was reused, so removing this intent cannot
                // affect an unrelated process.
                _store.Clear();
            }
            _log("The recorded gateway is no longer running; starting a new one.");
        }

        if (preparedRequest is null && _prepareArtifacts is not null)
        {
            await _prepareArtifacts(session, cancellationToken).ConfigureAwait(false);
        }
        GatewayStartRequest request = preparedRequest ??
            await _startRequestFactory(cancellationToken).ConfigureAwait(false);
        request = request with { AttemptId = attemptId ?? request.AttemptId };
        var pending = new GatewayRecord
        {
            SandboxId = session.SandboxId,
            LaunchPending = true,
            AttemptId = request.AttemptId,
            HelperPath = SessionHelperStager.ResolveStagedPath(session.WorkspacePath!),
            Port = request.Port,
            ProcessStartTimeUtc = _clock.GetUtcNow(),
            StartedUtc = _clock.GetUtcNow(),
            AutostartDisabled = autostartDisabledOverride ?? existing?.AutostartDisabled ?? false
        };
        _store.Write(pending);
        Report(progress, GatewayStartStage.Launching, "Launching the gateway.");
        GatewayStartOutcome started;
        try
        {
            started = await _client.StartAsync(session, request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (
            exception is SessionException or SessionLaunchException or Mxc.MxcException or IOException or UnauthorizedAccessException)
        {
            _log($"Gateway launch acknowledgement unavailable: {DiagnosticFailure.Describe(exception)}");
            return new GatewayStartResult(GatewayState.Unknown, pending, AlreadyRunning: false,
                "The gateway launch could not be confirmed; its attempt was retained. " +
                $"Run `clawctl gateway-service status` before taking further action. {exception.Message}",
                Created: true);
        }

        var record = new GatewayRecord
        {
            SandboxId = session.SandboxId,
            AttemptId = request.AttemptId,
            ProcessId = started.ProcessId,
            ProcessStartTimeUtc = started.ProcessStartTimeUtc,
            HelperPath = started.HelperPath,
            Port = request.Port,
            StatusPath = started.StatusPath,
            LogPath = started.LogPath,
            StartedUtc = _clock.GetUtcNow(),

            // An explicit earlier choice to disable logon recovery survives a
            // restart, so a later manual start does not quietly re-enable it.
            AutostartDisabled =
                autostartDisabledOverride ?? existing?.AutostartDisabled ?? false
        };

        _store.Write(record);

        SessionInspectResult observed = await WaitForListenerAsync(
            session, record, helperPath, progress, cancellationToken).ConfigureAwait(false);
        GatewayState resultState = Describe(record, observed).State;

        if (observed.ListeningPorts is { Count: > 0 })
        {
            record = record with { ObservedPorts = observed.ListeningPorts };
            _store.Write(record);
        }

        Report(
            progress,
            resultState switch
            {
                GatewayState.Running => GatewayStartStage.Listening,
                GatewayState.Starting => GatewayStartStage.GaveUpWaiting,
                _ => GatewayStartStage.GaveUpWaiting
            },
            resultState == GatewayState.Running
                ? $"The gateway is listening on {DescribePorts(record)}."
                : "The gateway is not listening yet.");

        var result = new GatewayStartResult(
            resultState,
            record,
            AlreadyRunning: false,
            resultState switch
            {
                GatewayState.Running => $"The gateway is running on {DescribePorts(record)}.",
                GatewayState.Starting =>
                    "The supervised gateway launch was accepted, but the gateway is not listening yet. " +
                    "Run `clawctl gateway-service status` to check again.",
                GatewayState.Unknown => $"The gateway launch could not be verified: {observed.Error}",
                GatewayState.Unhealthy => DescribeUnhealthy(record, observed),
                _ => DescribeExitedDuringStartup(record, observed)
            },
            Created: true,
            Maintenance: observed.Maintenance);

        // Every start path funnels through here: `gateway-service start` and
        // `restart`, and the automatic start after `openclaw`. Logging the
        // outcome once lets a bundle show what the user was told, including
        // the supervisor's reason when the gateway exited during startup.
        _log($"Gateway start finished: {result.State}. {DiagnosticFailure.SingleLine(result.Message)}");
        return result;
    }

    /// <summary>
    /// Stops the gateway and starts it again without releasing the lifecycle
    /// lock between the two operations.
    /// </summary>
    public async Task<GatewayRestartResult> RestartAsync(
        string helperPath,
        CancellationToken cancellationToken,
        IProgress<GatewayStartProgress>? progress = null)
    {
        using ISessionLockHandle handle = AcquireLock();
        bool autostartDisabled = _store.Read().Record?.AutostartDisabled ?? false;
        (SessionRecord Session, GatewayStartRequest Request)? replacement = null;
        GatewayStopResult stopped = await StopUnderLockAsync(
            helperPath,
            cancellationToken,
            beforeInspection: PrepareReplacementAsync).ConfigureAwait(false);
        if (!stopped.Succeeded)
        {
            return new GatewayRestartResult(stopped, Start: null);
        }

        GatewayStartResult started = replacement is { } prepared
            ? await StartPreparedUnderLockAsync(
                prepared.Session, existing: null, helperPath, cancellationToken, progress,
                autostartDisabled, preparedRequest: prepared.Request).ConfigureAwait(false)
            : await StartUnderLockAsync(
                helperPath, cancellationToken, progress, autostartDisabled).ConfigureAwait(false);
        return new GatewayRestartResult(stopped, started);

        async Task PrepareReplacementAsync()
        {
            _ = _requireSetup();
            SessionRecord session = await PrepareSessionUnderLockAsync(progress, cancellationToken)
                .ConfigureAwait(false);
            GatewayStartRequest request = await _startRequestFactory(cancellationToken).ConfigureAwait(false);
            await _requireNoPendingActivation(session, cancellationToken).ConfigureAwait(false);
            if (_prepareArtifacts is not null)
            {
                // Keep the existing Gateway alive if artifact preparation or the final request fails.
                // Preparation can change the recorded runtime path; do not launch the preflight request.
                await _prepareArtifacts(session, cancellationToken).ConfigureAwait(false);
                request = await _startRequestFactory(cancellationToken).ConfigureAwait(false);
            }
            replacement = (session, request);
            Report(progress, GatewayStartStage.Stopping, "Stopping the gateway.");
        }
    }

    /// <summary>
    /// Polls until a listener the gateway owns appears, or the budget is spent.
    /// </summary>
    /// <remarks>
    /// Every delay goes through the injected <see cref="TimeProvider"/>, so a
    /// test drives the whole budget without waiting for real time.
    ///
    /// Only the "process is alive but has not bound yet" case is worth waiting
    /// on. An inspection error or a process that has already gone means waiting
    /// longer changes nothing, so the loop stops immediately rather than
    /// spending the budget on a decided outcome.
    /// </remarks>
    private async Task<SessionInspectResult> WaitForListenerAsync(
        SessionRecord session,
        GatewayRecord record,
        string helperPath,
        IProgress<GatewayStartProgress>? progress,
        CancellationToken cancellationToken)
    {
        DateTimeOffset deadline = _clock.GetUtcNow() + ListenerWaitBudget;
        bool reportedWaiting = false;

        while (true)
        {
            SessionInspectResult observed = await InspectAsync(
                session, record, helperPath, cancellationToken).ConfigureAwait(false);

            if (observed.IsOwnedAndHealthy ||
                observed.Error is not null ||
                observed.SupervisorState == SessionSupervisorStatus.ExitedState ||
                !(observed.ProcessFound && observed.StartTimeMatches) ||
                _clock.GetUtcNow() >= deadline)
            {
                return observed;
            }

            if (!reportedWaiting)
            {
                reportedWaiting = true;
                Report(
                    progress,
                    GatewayStartStage.WaitingForListener,
                    "Waiting for the gateway to start listening.");
            }

            await Task.Delay(ListenerPollInterval, _clock, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static void Report(
        IProgress<GatewayStartProgress>? progress,
        GatewayStartStage stage,
        string message) =>
        progress?.Report(new GatewayStartProgress(stage, message));

    /// <summary>
    /// Names the port a user should actually connect to.
    /// </summary>
    /// <remarks>
    /// Prefers what was observed over what was requested, because OpenClaw
    /// resolves the port from its own configuration and the observed value is
    /// the only one that is true.
    /// </remarks>
    internal static string DescribePorts(GatewayRecord record)
    {
        if (record.ObservedPorts is { Count: > 0 } ports)
        {
            return ports.Count == 1
                ? $"port {ports[0]}"
                : $"ports {string.Join(", ", ports)}";
        }

        return record.Port is int pinned
            ? $"port {pinned}"
            : "its configured port";
    }

    /// <summary>
    /// Stops the gateway without removing the session or the user's data.
    /// </summary>
    public async Task<GatewayStopResult> StopAsync(
        string helperPath,
        CancellationToken cancellationToken,
        string? ifAttemptId = null)
    {
        if (ifAttemptId is not null && !GatewayLaunchAttempt.IsValid(ifAttemptId))
        {
            throw new ArgumentException("The launch attempt must be a nonempty lowercase GUID in N format.", nameof(ifAttemptId));
        }
        using ISessionLockHandle handle = AcquireLock();
        if (ifAttemptId is not null)
        {
            GatewayStateResult current = _store.Read();
            if (current.Record?.AttemptId != ifAttemptId)
            {
                return new GatewayStopResult(false,
                    "The gateway launch attempt no longer matches; nothing was stopped.",
                    current.Detail, Succeeded: false,
                    AttemptId: ifAttemptId, Refusal: "attempt-mismatch");
            }
        }
        GatewayStopResult result = await StopUnderLockAsync(helperPath, cancellationToken).ConfigureAwait(false);
        return result with
        {
            AttemptId = ifAttemptId,
            Refusal = ifAttemptId is not null && !result.Succeeded ? "ownership-unverified" : null
        };
    }

    internal async Task<GatewayStopResult> StopUnderLockAsync(
        string helperPath,
        CancellationToken cancellationToken,
        bool clearRecord = true,
        bool allowUnconfirmedLaunch = false,
        bool allowUnavailableInspection = false,
        Func<Task>? beforeInspection = null)
    {
        GatewayStateResult state = _store.Read();
        if (state.Record is { LaunchPending: true, AttemptId: null } ||
            state.Record?.LaunchPending == true && allowUnconfirmedLaunch)
        {
            if (allowUnconfirmedLaunch)
            {
                if (clearRecord)
                {
                    _store.Clear();
                }

                return new GatewayStopResult(
                    Stopped: false,
                    "The unconfirmed gateway launch record was removed before session teardown.");
            }

            return new GatewayStopResult(false,
                "The previous launch was not confirmed; its ownership intent was retained.",
                "Use `clawctl teardown` to stop/deprovision the owned session through MXC.", false);
        }
        if (state.Record is null)
        {
            return new GatewayStopResult(
                Stopped: false,
                "No gateway was recorded, so there was nothing to stop.",
                state.Fault == GatewayStateFault.Missing ? null : state.Detail,
                state.Fault == GatewayStateFault.Missing);
        }

        SessionStatus session = _sessions.GetRecordedStatus();
        if (session.Record is null)
        {
            return new GatewayStopResult(
                Stopped: false,
                "The gateway's session is not readable; its record was retained.",
                session.Detail, Succeeded: false);
        }

        if (!string.Equals(session.Record.SandboxId, state.Record.SandboxId, StringComparison.Ordinal))
        {
            return new GatewayStopResult(false,
                "The gateway record belongs to a different session.", Succeeded: false);
        }

        if (beforeInspection is not null)
        {
            await beforeInspection().ConfigureAwait(false);
        }

        SessionInspectResult inspection = await InspectAsync(
            session.Record,
            state.Record,
            helperPath,
            cancellationToken).ConfigureAwait(false);

        if (inspection.Error is not null)
        {
            // Nothing is killed on a guess. Acting on an unverified identifier
            // could stop an unrelated process that inherited it.
            return allowUnavailableInspection
                ? new GatewayStopResult(
                    Stopped: false,
                    "Guest gateway inspection was unavailable; session removal will proceed without guest confirmation.",
                    inspection.Error)
                : new GatewayStopResult(
                    Stopped: false,
                    "The gateway could not be stopped because its state could not " +
                    "be established. Re-run `clawctl teardown --force` to remove the owned session without guest confirmation.",
                    inspection.Error, Succeeded: false);
        }

        if (!inspection.ProcessFound || !inspection.StartTimeMatches)
        {
            if (clearRecord)
            {
                _store.Clear();
            }
            return new GatewayStopResult(
                Stopped: false,
                "The recorded gateway was no longer running, so its record was " +
                "removed.");
        }

        SessionInspectResult stopped;
        try
        {
            stopped = await _client.StopAsync(session.Record, state.Record, helperPath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (
            exception is SessionException or SessionLaunchException or Mxc.MxcException or IOException or UnauthorizedAccessException)
        {
            _log($"Gateway stop acknowledgement unavailable: {DiagnosticFailure.Describe(exception)}");
            return new GatewayStopResult(false,
                "The gateway stop could not be confirmed; its record was retained.",
                exception.Message, Succeeded: false);
        }

        if (stopped.Error is not null || (stopped.ProcessFound && stopped.StartTimeMatches))
        {
            return new GatewayStopResult(false,
                "The gateway stop could not be verified; its record was retained.",
                stopped.Error, Succeeded: false);
        }
        if (clearRecord)
        {
            _store.Clear();
        }
        return new GatewayStopResult(Stopped: true, "The gateway is stopped.");
    }

    private async Task<SessionInspectResult> InspectAsync(
        SessionRecord session,
        GatewayRecord gateway,
        string helperPath,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _client
                .InspectAsync(session, gateway, helperPath, cancellationToken)
                .ConfigureAwait(false);
        }

        catch (Exception exception) when (IsInspectionFailure(exception))
        {
            _log($"Gateway inspection failed: {DiagnosticFailure.Describe(exception)}");
            return new SessionInspectResult { Error = exception.Message };
        }
    }

    private static bool IsInspectionFailure(Exception exception) =>
        exception is SessionException or SessionLaunchException or Mxc.MxcException or IOException or UnauthorizedAccessException;

    private static GatewayStatusReport Describe(
        GatewayRecord record,
        SessionInspectResult inspection)
    {
        if (inspection.Error is not null)
        {
            return new GatewayStatusReport(
                GatewayState.Unknown,
                record,
                "The gateway's state could not be established.",
                inspection.Error);
        }

        if (inspection.SupervisorState == SessionSupervisorStatus.ExitedState)
        {
            return new GatewayStatusReport(
                GatewayState.Stopped,
                record,
                "The gateway is not running.",
                DescribeStoppedGateway(record, inspection),
                Maintenance: inspection.Maintenance);
        }

        if (inspection.IsOwnedAndHealthy)
        {
            return new GatewayStatusReport(
                GatewayState.Running,
                record with { ObservedPorts = inspection.ListeningPorts },
                $"The gateway is running on " +
                $"{DescribePorts(record with { ObservedPorts = inspection.ListeningPorts })}.");
        }

        if (!inspection.ProcessFound || !inspection.StartTimeMatches)
        {
            return new GatewayStatusReport(
                GatewayState.Stopped,
                record,
                "The gateway is not running.",
                inspection.ProcessFound
                    ? "The recorded process identifier now belongs to an " +
                      "unrelated process."
                    : DescribeStoppedGateway(record, inspection));
        }

        if (!inspection.PortListening &&
            inspection.ListeningPorts is not { Count: > 0 } &&
            record.ObservedPorts is not { Count: > 0 })
        {
            return new GatewayStatusReport(
                GatewayState.Starting,
                record,
                "The supervised gateway launch is still starting; no listener is available.",
                "Run `clawctl gateway-service status` to check again or " +
                "`clawctl collect-logs` to inspect startup. " +
                "Use `clawctl gateway-service stop` to stop the owned launch.");
        }

        return new GatewayStatusReport(
            GatewayState.Unhealthy,
            record,
            "The gateway is running but is not serving.",
            DescribeUnhealthy(record, inspection));
    }

    /// <summary>
    /// Explains a gateway that is no longer running, in the supervisor's words.
    /// </summary>
    /// <remarks>
    /// The log sits in the shared workspace, which the guest can write, so the
    /// message names the bundle rather than a path to open. `clawctl
    /// collect-logs` gathers the launch log and supervisor status of this and
    /// earlier launches, with reparse-point checks and redaction.
    /// </remarks>
    private static string? DescribeStoppedGateway(
        GatewayRecord record,
        SessionInspectResult inspection)
    {
        _ = record;
        if (string.IsNullOrWhiteSpace(inspection.SupervisorDetail))
        {
            return null;
        }

        return $"The supervisor reported: {inspection.SupervisorDetail} " +
            FailedStartupGuidance;
    }

    private static string DescribeExitedDuringStartup(
        GatewayRecord record,
        SessionInspectResult inspection) =>
        DescribeStoppedGateway(record, inspection) is string detail
            ? $"The gateway process exited during startup. {detail}"
            : "The gateway process exited during startup. " +
              FailedStartupGuidance;

    /// <summary>
    /// Explains an unhealthy gateway in terms of what was observed.
    /// </summary>
    /// <remarks>
    /// A pinned port that nothing in our process tree listens on is its own
    /// diagnosis: OpenClaw's configuration moved the gateway somewhere else.
    /// </remarks>
    private static string DescribeUnhealthy(
        GatewayRecord record, SessionInspectResult inspection)
    {
        if (record.Port is int pinned &&
            inspection.ListeningPorts is { Count: > 0 } observed &&
            !observed.Contains(pinned))
        {
            return $"The gateway is listening on {string.Join(", ", observed)} " +
                $"rather than the configured port {pinned}. Check `gateway.port` " +
                "in the agent's OpenClaw configuration.";
        }

        if (record.Port is int configured)
        {
            return inspection.PortListening
                ? $"Port {configured} is in use by something that is not the gateway."
                : $"The gateway is not listening on port {configured}.";
        }

        return "The gateway is not listening on any port. Inspect its log.";
    }

    private ISessionLockHandle AcquireLock() =>
        _lifecycleLock.TryAcquire(SessionCoordinator.DefaultLockTimeout)
            ?? throw new SessionBusyException(SessionCoordinator.DefaultLockTimeout);
}

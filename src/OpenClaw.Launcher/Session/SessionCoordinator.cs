using System.Diagnostics.CodeAnalysis;
using OpenClaw.Launcher.Mxc;

namespace OpenClaw.Launcher.Session;

/// <summary>
/// A session lifecycle operation could not proceed.
/// </summary>
internal class SessionException : Exception
{
    public SessionException()
    {
    }

    public SessionException(string message)
        : base(message)
    {
    }

    public SessionException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// The current installation or machine cannot host an isolated session.
/// </summary>
internal sealed class SessionCapabilityUnavailableException : SessionException
{
    public SessionCapabilityUnavailableException()
    {
    }

    public SessionCapabilityUnavailableException(string message)
        : base(message)
    {
    }

    public SessionCapabilityUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Windows refused the isolated session because this process does not run
/// under an interactive logon. The user can act on it, so it is reported as
/// an expected refusal rather than a defect.
/// </summary>
internal sealed class InteractiveLogonRequiredException : SessionException
{
    public InteractiveLogonRequiredException()
    {
    }

    public InteractiveLogonRequiredException(string message)
        : base(message)
    {
    }

    public InteractiveLogonRequiredException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Setup evidence names an isolated session whose ownership record is
/// missing, so the command refuses rather than replace, clear, or start it.
/// </summary>
/// <remarks>
/// The message names the evidence to preserve and the deliberate recovery,
/// so it is reported as an expected refusal rather than a defect.
/// </remarks>
[SuppressMessage(
    "Design",
    "CA1032:Implement standard exception constructors",
    Justification =
        "The message must name the surviving setup record and its recovery; " +
        "a caller-supplied message could omit either.")]
internal sealed class UnownedSetupEvidenceException : SessionException
{
    public UnownedSetupEvidenceException(string setupPath)
        : base(SessionCoordinator.DescribeUnownedSetupEvidence(setupPath))
    {
    }
}

/// <summary>
/// The isolation backend no longer recognizes the recorded provision.
/// </summary>
/// <remarks>
/// Explicit setup replaces it without deprovisioning the previous agent, so
/// the message names that preservation path. The backend's own remediation
/// text names OS tooling that cannot produce an agent this installation owns,
/// and remains only in the inner exception for diagnostics.
/// </remarks>
[SuppressMessage(
    "Design",
    "CA1032:Implement standard exception constructors",
    Justification =
        "The message must name the replacement and recovery path; a " +
        "caller-supplied message could instead repeat the backend's advice.")]
internal sealed class RecordedSessionMissingException : SessionException
{
    public RecordedSessionMissingException(string? agentUserName, Exception innerException)
        : base(SessionCoordinator.DescribeMissingProvision(agentUserName), innerException)
    {
    }
}

/// <summary>
/// The recorded session exists but cannot be used, and replacing it silently
/// would risk abandoning a live backend session.
/// </summary>
[SuppressMessage(
    "Design",
    "CA1032:Implement standard exception constructors",
    Justification =
        "The fault is what callers act on: it distinguishes a missing record " +
        "from one that is merely unreadable, which decides whether replacing " +
        "the session is safe. A message-only constructor would allow that " +
        "distinction to be lost.")]
internal sealed class SessionStateException : SessionException
{
    public SessionStateException(SessionStateFault fault, string detail)
        : base(detail) => Fault = fault;

    public SessionStateFault Fault { get; }
}

/// <summary>
/// Another process held the lifecycle lock for longer than the caller allowed.
/// </summary>
[SuppressMessage(
    "Design",
    "CA1032:Implement standard exception constructors",
    Justification =
        "The timeout is the message: this exception exists to tell the user " +
        "how long another process was given before the wait was abandoned. A " +
        "message-only form would let that number be omitted or contradicted.")]
internal sealed class SessionBusyException : SessionException
{
    public SessionBusyException(TimeSpan timeout)
        : base(
            "Another OpenClaw process is changing the session and did not " +
            $"finish within {timeout.TotalSeconds:0.#} seconds.")
    {
    }
}

/// <summary>
/// What status established about the owned session.
/// </summary>
internal enum SessionAvailability
{
    /// <summary>No session has been recorded; a first one may be created.</summary>
    None,

    /// <summary>A usable record exists but its backend state is not known.</summary>
    Recorded,

    /// <summary>A record exists but cannot be used. Recovery is required.</summary>
    Unusable,

    /// <summary>The backend accepted the recorded provision and started it.</summary>
    Running,

    /// <summary>The backend explicitly reported that the recorded provision is missing.</summary>
    Stale,

    /// <summary>The MXC runtime or backend could not be reached.</summary>
    BackendUnavailable,

    /// <summary>The MXC backend returned an error other than a missing provision.</summary>
    BackendError,
}

/// <summary>
/// What the local record says. Liveness is deliberately not claimed here: the
/// backend offers no authoritative session enumeration, so recorded identity
/// and live evidence must stay separate.
/// </summary>
internal sealed record SessionStatus(
    SessionAvailability Availability,
    SessionRecord? Record,
    SessionStateFault? Fault,
    string? Detail);

/// <summary>
/// The outcome of removing the owned session.
/// </summary>
/// <param name="Removed">False when there was nothing to remove.</param>
/// <param name="StopFailure">
/// Set when stop failed but deprovision was still attempted, so the caller can
/// report the degraded path instead of claiming a clean teardown.
/// </param>
internal sealed record SessionRemovalResult(bool Removed, string? StopFailure);

/// <summary>
/// The result of ensuring that an owned session is started.
/// </summary>
/// <param name="Record">The started session record.</param>
/// <param name="SupersededRecord">
/// The previously owned record MXC explicitly reported as stale, when setup
/// had to replace it.
/// </param>
internal sealed record SessionStartResult(
    SessionRecord Record,
    SessionRecord? SupersededRecord);

/// <summary>
/// Owns this installation's isolated session across processes.
/// </summary>
internal sealed class SessionCoordinator
{
    public static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(30);

    private readonly IMxcSessionClient _backend;
    private readonly SessionStateStore _store;
    private readonly ISessionLock _lifecycleLock;
    private readonly string _applicationId;
    private readonly Action<string> _log;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _lockTimeout;

    public SessionCoordinator(
        IMxcSessionClient backend,
        SessionStateStore store,
        ISessionLock lifecycleLock,
        string applicationId,
        Action<string> log,
        TimeProvider? clock = null,
        TimeSpan? lockTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(lifecycleLock);
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationId);
        ArgumentNullException.ThrowIfNull(log);

        _backend = backend;
        _store = store;
        _lifecycleLock = lifecycleLock;
        _applicationId = applicationId;
        _log = log;
        _clock = clock ?? TimeProvider.System;
        _lockTimeout = lockTimeout ?? DefaultLockTimeout;
    }

    /// <summary>
    /// Reports the recorded session without provisioning, starting, or writing.
    /// </summary>
    public SessionStatus GetRecordedStatus()
    {
        SessionStateResult result = _store.Read(_applicationId);
        if (result.Record is not null)
        {
            return new SessionStatus(
                SessionAvailability.Recorded,
                result.Record,
                null,
                null);
        }

        SessionAvailability availability = result.Fault == SessionStateFault.Missing
            ? SessionAvailability.None
            : SessionAvailability.Unusable;

        return new SessionStatus(availability, null, result.Fault, result.Detail);
    }

    /// <summary>
    /// Establishes whether the recorded provision can be started by MXC without
    /// creating or replacing a session.
    /// </summary>
    /// <remarks>
    /// IsolationSession has no separate per-provision read API. Starting a
    /// recorded provision is its state-aware probe: it succeeds only when that
    /// exact backend provision exists and leaves no host record changes.
    /// </remarks>
    public async Task<SessionStatus> ProbeRecordedStatusAsync(
        CancellationToken cancellationToken)
    {
        using ISessionLockHandle handle = AcquireLock();

        SessionStatus status = GetRecordedStatus();
        if (status.Record is null)
        {
            return status;
        }

        try
        {
            await StartAsync(status.Record, cancellationToken).ConfigureAwait(false);
            return new SessionStatus(
                SessionAvailability.Running,
                status.Record,
                null,
                "MXC started the recorded provision.");
        }
        catch (MxcException exception) when (exception.Code == MxcErrorCode.StaleId)
        {
            _log($"MXC reported the recorded provision missing: {DiagnosticFailure.Describe(exception)}");
            return new SessionStatus(
                SessionAvailability.Stale,
                status.Record,
                null,
                DescribeMissingProvision(status.Record.AgentUserName));
        }
        catch (MxcException exception) when (exception.Code == MxcErrorCode.RuntimeUnavailable)
        {
            _log($"The MXC runtime could not start the recorded provision: {DiagnosticFailure.Describe(exception)}");
            return new SessionStatus(
                SessionAvailability.BackendUnavailable,
                status.Record,
                null,
                exception.Message);
        }
        catch (MxcException exception)
        {
            _log($"MXC could not start the recorded provision: {DiagnosticFailure.Describe(exception)}");
            return new SessionStatus(
                SessionAvailability.BackendError,
                status.Record,
                null,
                exception.Message);
        }
    }

    /// <summary>
    /// Returns the owned, started session, creating it only on first use.
    /// </summary>
    public async Task<SessionRecord> EnsureStartedAsync(
        CancellationToken cancellationToken) =>
        (await EnsureStartedWithResultAsync(cancellationToken).ConfigureAwait(false)).Record;

    /// <summary>
    /// Returns the owned, started session and identifies an explicitly stale
    /// record when setup replaced it.
    /// </summary>
    internal async Task<SessionStartResult> EnsureStartedWithResultAsync(
        CancellationToken cancellationToken)
    {
        using ISessionLockHandle handle = AcquireLock();

        SessionStateResult state = _store.Read(_applicationId);
        if (state.Record is not null)
        {
            _log("Reusing the recorded OpenClaw session.");
            try
            {
                await StartAsync(state.Record, cancellationToken)
                    .ConfigureAwait(false);
                return new SessionStartResult(state.Record, null);
            }
            catch (MxcException exception) when (exception.Code == MxcErrorCode.StaleId)
            {
                _log(
                    "The recorded OpenClaw provision no longer exists " +
                    $"({DiagnosticFailure.Describe(exception)}). " +
                    "Provisioning a replacement for this installation.");
                SessionRecord replacement = await ProvisionAndStartAsync(
                    GetSupersededSandboxIds(state.Record),
                    cancellationToken)
                    .ConfigureAwait(false);
                return new SessionStartResult(replacement, state.Record);
            }
        }

        if (state.Fault != SessionStateFault.Missing)
        {
            // Provisioning over a record we merely failed to read would abandon
            // a live backend session and the user's guest profile with it.
            throw new SessionStateException(state.Fault!.Value, state.Detail!);
        }

        _log("Creating the first OpenClaw session for this installation.");
        SessionRecord provisioned = await ProvisionAndStartAsync([], cancellationToken)
            .ConfigureAwait(false);
        return new SessionStartResult(provisioned, null);
    }

    private async Task<SessionRecord> ProvisionAndStartAsync(
        IReadOnlyList<string> supersededSandboxIds,
        CancellationToken cancellationToken)
    {
        MxcProvisionResult provisioned = await _backend
            .ProvisionAsync(new MxcProvisionRequest(_applicationId), cancellationToken)
            .ConfigureAwait(false);

        // Ownership is recorded before the session is started. A crash between
        // provision and start would otherwise leave a sandbox nothing claims,
        // and the backend cannot be asked which sandboxes are ours.
        var record = new SessionRecord
        {
            SandboxId = provisioned.SandboxId.Value,
            ApplicationId = _applicationId,
            AgentUserName = provisioned.Metadata?.AgentUserName,
            AgentUserSid = provisioned.Metadata?.AgentUserSid,
            WorkspacePath = provisioned.Metadata?.EphemeralWorkspacePath,
            Generation = Guid.NewGuid().ToString("N"),
            CreatedUtc = _clock.GetUtcNow(),
            SupersededSandboxIds = [.. supersededSandboxIds],
        };
        try
        {
            _store.Write(record);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _log(
                "The new session could not be recorded: " +
                $"{DiagnosticFailure.Describe(exception)}. Deprovisioning this attempt.");
            try
            {
                await _backend.DeprovisionAsync(provisioned.SandboxId, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (MxcException cleanup)
            {
                _log(
                    "Deprovisioning the unrecorded session failed: " +
                    $"{DiagnosticFailure.Describe(cleanup)}");
                throw new SessionException(
                    $"The session record could not be saved, and deprovision failed: {cleanup.Message}. " +
                    $"Recover the owned sandbox ID from diagnostics before retrying. ID: {provisioned.SandboxId.Value}",
                    exception);
            }
            throw;
        }

        await StartAsync(record, cancellationToken).ConfigureAwait(false);
        return record;
    }

    private static IReadOnlyList<string> GetSupersededSandboxIds(SessionRecord record) =>
        [.. (record.SupersededSandboxIds ?? [])
            .Append(record.SupersededSandboxId)
            .Append(record.SandboxId)
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Select(static id => id!)
            .Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// Starts the recorded session without provisioning a replacement.
    /// </summary>
    /// <remarks>
    /// OpenClaw execution and gateway recovery use this path after explicit
    /// setup. A missing record is a setup error, never permission to create a
    /// new session implicitly.
    /// </remarks>
    public async Task<SessionRecord> StartRecordedAsync(
        CancellationToken cancellationToken)
    {
        using ISessionLockHandle handle = AcquireLock();

        SessionRecord record = RequireUsableRecordOrNull()
            ?? throw new SessionException(
                "No isolated session is recorded. Run `clawctl setup` first.");

        try
        {
            await StartAsync(record, cancellationToken).ConfigureAwait(false);
        }
        catch (MxcException exception) when (exception.Code == MxcErrorCode.StaleId)
        {
            throw new RecordedSessionMissingException(record.AgentUserName, exception);
        }

        return record;
    }

    /// <summary>
    /// Explains a recorded provision the backend no longer recognizes, and
    /// the setup-then-recover path that keeps the previous agent's state.
    /// </summary>
    internal static string DescribeMissingProvision(string? agentUserName) =>
        "The isolated session recorded for this installation" +
        (string.IsNullOrWhiteSpace(agentUserName) ? string.Empty : $" (agent {agentUserName})") +
        " no longer exists in Windows. Run `clawctl setup` to create a replacement. " +
        "Setup keeps the previous agent's profile, so `clawctl recover` can then " +
        "bring that agent's state across from its profile folder.";

    /// <summary>
    /// Stops the session, keeping the provision and the guest profile.
    /// </summary>
    /// <returns>False when no session is recorded.</returns>
    public async Task<bool> StopAsync(CancellationToken cancellationToken)
    {
        using ISessionLockHandle handle = AcquireLock();

        SessionRecord? record = RequireUsableRecordOrNull();
        if (record is null)
        {
            return false;
        }

        await _backend
            .StopAsync(record.ToSandboxIdOrThrow(), cancellationToken)
            .ConfigureAwait(false);
        _log("Stopped the OpenClaw session; its profile and data are retained.");
        return true;
    }

    /// <summary>
    /// Stops and deprovisions the session, then forgets it.
    /// </summary>
    /// <remarks>
    /// This destroys the guest profile and workspace. The local record is
    /// cleared only after deprovision succeeds, so a failed teardown leaves the
    /// session owned rather than orphaned beyond recovery.
    /// </remarks>
    public async Task<SessionRemovalResult> RemoveAsync(
        CancellationToken cancellationToken)
    {
        using ISessionLockHandle handle = AcquireLock();
        return await RemoveUnderLockAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Checks ownership evidence while the caller holds the lifecycle lock.</summary>
    internal void RequireRecordedOwnershipOrCleanState(SetupStateStore setup)
    {
        if (RequireUsableRecordOrNull() is null &&
            MayLocateProvision(setup.Read(_applicationId)))
        {
            // A surviving marker can locate a lost provision, but cannot authorize
            // backend operations without the complete owned-session record.
            throw new UnownedSetupEvidenceException(setup.FilePath);
        }
    }

    /// <summary>
    /// Whether setup evidence could identify a provision whose session record is missing.
    /// </summary>
    /// <remarks>
    /// Setup writes its Preparing marker before provisioning and records a
    /// sandbox ID only when it completes, so a readable marker without one
    /// locates nothing and stays ordinary setup or teardown recovery. A marker
    /// this build cannot interpret is kept, because it may name a provision.
    /// </remarks>
    internal static bool MayLocateProvision(SetupStateResult setup) =>
        setup.Record is { } record
            ? !string.IsNullOrWhiteSpace(record.SandboxId)
            : setup.Fault != SetupStateFault.Missing;

    /// <summary>Explains why setup evidence without a session record is kept.</summary>
    internal static string DescribeUnownedSetupEvidence(string setupPath) =>
        $"The session record is missing, but setup evidence remains at '{setupPath}'. " +
        "The original isolated session may still exist. Setup and teardown cannot " +
        "replace or clear this evidence without the ownership record. Preserve it " +
        "for investigation, or use `clawctl setup --fresh --force` only to deliberately " +
        "abandon unresolved resources, not to reclaim them.";

    internal async Task<SessionRemovalResult> RemoveUnderLockAsync(
        CancellationToken cancellationToken)
    {
        SessionRecord? record = RequireUsableRecordOrNull();
        if (record is null)
        {
            return new SessionRemovalResult(false, null);
        }

        MxcSandboxId sandboxId = record.ToSandboxIdOrThrow();

        string? stopFailure = null;
        try
        {
            await _backend.StopAsync(sandboxId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (MxcException exception)
        {
            // Deprovision is what actually releases the account, profile, and
            // workspace. Abandoning removal because stop failed would leave
            // more behind than continuing does, so the failure is reported
            // rather than used to stop the teardown.
            stopFailure = exception.Message;
            _log(
                "Stop failed before removal; continuing to deprovision: " +
                DiagnosticFailure.Describe(exception));
        }

        await _backend.DeprovisionAsync(sandboxId, cancellationToken)
            .ConfigureAwait(false);
        _store.Clear();
        _log("Removed the OpenClaw session and its guest profile.");
        return new SessionRemovalResult(true, stopFailure);
    }

    /// <summary>
    /// Discards the local record without contacting the backend.
    /// </summary>
    /// <remarks>
    /// This is the deliberate escape from a record that cannot be read well
    /// enough to deprovision. It abandons whatever the backend still holds, so
    /// it is never reached implicitly by another operation.
    /// </remarks>
    public void ForgetRecordedState()
    {
        using ISessionLockHandle handle = AcquireLock();
        _store.Clear();
        _log("Discarded the local session record without contacting the backend.");
    }

    private async Task StartAsync(
        SessionRecord record,
        CancellationToken cancellationToken)
    {
        // Start is issued on every path, including reuse. A stopped session
        // fails execution with backend_error rather than restarting itself, and
        // the backend offers no way to ask whether a session is running, so the
        // only way to guarantee a usable session is to start it.
        await _backend
            .StartAsync(record.ToSandboxIdOrThrow(), cancellationToken)
            .ConfigureAwait(false);
    }

    private SessionRecord? RequireUsableRecordOrNull()
    {
        SessionStateResult state = _store.Read(_applicationId);
        if (state.Record is not null)
        {
            return state.Record;
        }

        if (state.Fault == SessionStateFault.Missing)
        {
            return null;
        }

        throw new SessionStateException(state.Fault!.Value, state.Detail!);
    }

    private ISessionLockHandle AcquireLock() =>
        _lifecycleLock.TryAcquire(_lockTimeout)
        ?? throw new SessionBusyException(_lockTimeout);
}

internal static class SessionRecordExtensions
{
    public static MxcSandboxId ToSandboxIdOrThrow(this SessionRecord record) =>
        MxcSandboxId.Parse(record.SandboxId);
}

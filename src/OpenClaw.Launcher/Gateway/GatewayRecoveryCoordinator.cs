using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using OpenClaw.Launcher.Session;

namespace OpenClaw.Launcher.Gateway;

internal sealed record GatewayRecoveryCommandResult(
    string Action,
    string Outcome,
    GatewayRecoveryOperation? Operation = null,
    string? Reason = null,
    string? Detail = null) : IClawCtlResult
{
    public string Command => $"gateway-service repair {Action}";
    public int ExitCode => Outcome is "queued" or "running" or "completed" ? 0 : 1;
}

internal sealed class GatewayRecoveryCoordinator(
    GatewayRecoveryOperationStore store,
    ISessionLock journalLock,
    ISessionLock lifecycleLock,
    Func<GatewayRecoveryTarget?> readTarget,
    Func<GatewayRecoveryCapability> readCapability,
    Action<string> startWorker,
    Func<CancellationToken, Task> prepareArtifacts,
    Func<CancellationToken, Task<SessionCommandCaptureResult>> plan,
    Action<string> log,
    TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public GatewayRecoveryCommandResult Start(string id, bool restart)
    {
        GatewayRecoveryTarget? observedTarget = readTarget();
        using (ISessionLockHandle read = Acquire(journalLock))
        {
            GatewayRecoveryOperation? requested = store.Read(id);
            if (requested is not null)
            {
                return requested.Target == observedTarget && requested.Restart == restart
                    ? Result("start", requested)
                    : Conflict(requested);
            }
            GatewayRecoveryOperation? running = store.ReadAll().FirstOrDefault(operation => !operation.Terminal);
            if (running?.Target == observedTarget && running is not null)
            {
                return Result("start", running);
            }
        }
        using ISessionLockHandle lifecycle = Acquire(lifecycleLock);
        using ISessionLockHandle journal = Acquire(journalLock);
        GatewayRecoveryTarget target = readTarget()
            ?? throw new SessionException("Recovery requires a ready recorded session. Run `clawctl setup` explicitly.");
        GatewayRecoveryOperation? existing = store.Read(id);
        if (existing is not null)
        {
            return existing.Target == target && existing.Restart == restart
                ? Result("start", existing)
                : Conflict(existing);
        }
        GatewayRecoveryOperation? active = store.ReadAll().FirstOrDefault(operation => !operation.Terminal);
        if (active is not null)
        {
            // Unknown work from an older target is not retired to admit a new one.
            return active.Target == target
                ? Result("start", active)
                : new("start", "blocked", active, "target-changed",
                    "An unfinished operation belongs to an earlier package or session. Preserve its journal and collect diagnostics.");
        }

        var accepted = new GatewayRecoveryOperation
        {
            Id = id,
            Target = target,
            Restart = restart,
            UpdatedUtc = _clock.GetUtcNow()
        };
        store.Write(accepted);
        try
        {
            startWorker(id);
        }
        catch (Exception exception) when (exception is Win32Exception or SessionException)
        {
            log($"Recovery worker could not start: {DiagnosticFailure.Describe(exception)}");
            accepted = accepted with
            {
                Phase = "finished",
                Outcome = "failed",
                Reason = "worker-start-failed",
                Detail = "The recovery worker could not be launched. No recovery work ran.",
                UpdatedUtc = _clock.GetUtcNow()
            };
            store.Write(accepted);
            return Result("start", accepted);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            InvalidOperationException)
        {
            // A failed launch acknowledgement is not proof the worker did not
            // start. Retain the same id; a retry must query, not launch again.
            log($"Recovery worker acknowledgement unavailable: {DiagnosticFailure.Describe(exception)}");
            accepted = accepted with { Reason = "worker-unconfirmed" };
            store.Write(accepted);
            return new("start", "unknown", accepted, "worker-unconfirmed",
                "The request is durable but worker activation was not confirmed. Query the same operation id; do not replay repair.");
        }
        return Result("start", accepted);
    }

    public GatewayRecoveryCommandResult Status(string id)
    {
        using ISessionLockHandle journal = Acquire(journalLock, TimeSpan.FromSeconds(30));
        GatewayRecoveryOperation? operation = store.Read(id);
        if (operation is null)
        {
            return new("status", "not-found", Reason: "operation-not-found",
                Detail: "No recovery operation with this id has been accepted.");
        }
        if (operation.Target != readTarget())
        {
            return new("status", "expired", operation, "target-changed",
                "The package or session no longer matches this operation. No recovery work was replayed.");
        }
        if (operation.Outcome == "running" && !IsWorkerRunning(operation))
        {
            return new("status", "unknown", operation, "worker-unconfirmed",
                "The worker is no longer observable. Its last confirmed steps are retained; do not replay Doctor.");
        }
        return Result("status", operation);
    }

    public GatewayRecoveryCommandResult CancelStart(string id)
    {
        using ISessionLockHandle journal = Acquire(journalLock);
        GatewayRecoveryOperation? operation = store.Read(id);
        if (operation is null)
        {
            return new("cancel-start", "not-found", Reason: "operation-not-found");
        }
        operation = operation with { StartRevoked = true, UpdatedUtc = _clock.GetUtcNow() };
        store.Write(operation);
        return Result("cancel-start", operation);
    }

    public async Task<GatewayRecoveryCommandResult> RunAsync(string id, CancellationToken cancellationToken)
    {
        GatewayRecoveryOperation operation;
        using (ISessionLockHandle journal = Acquire(journalLock, TimeSpan.FromSeconds(30)))
        {
            operation = store.Read(id) ?? throw new SessionException("The recovery request has not been accepted.");
            if (operation.Outcome != "queued")
            {
                return Result("run", operation);
            }
            using Process worker = Process.GetCurrentProcess();
            operation = operation with
            {
                Phase = "preparing",
                Outcome = "running",
                UpdatedUtc = _clock.GetUtcNow(),
                WorkerProcessId = worker.Id,
                WorkerStartTimeUtc = worker.StartTime.ToUniversalTime()
            };
            store.Write(operation);
        }
        try
        {
            // Acceptance can still hold its locks while dispatching us.
            // Claim the journal first so status can observe this handoff.
            using ISessionLockHandle? lifecycle = lifecycleLock.TryAcquire(TimeSpan.FromSeconds(30));
            if (lifecycle is null)
            {
                return FinishUnderLock(operation, "blocked", "lifecycle-busy");
            }
            if (operation.Target != readTarget())
            {
                return FinishUnderLock(operation, "expired", "target-changed");
            }
            GatewayRecoveryCapability capability = readCapability();
            if (capability.DoctorUpdatePhaseProtocol != 1)
            {
                return FinishUnderLock(operation, "blocked", capability.Reason ?? "payload-unsupported");
            }
            await prepareArtifacts(cancellationToken).ConfigureAwait(false);
            SessionCommandCaptureResult receipt = await plan(cancellationToken).ConfigureAwait(false);
            using JsonDocument document = JsonDocument.Parse(receipt.StandardOutput);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("schema", out JsonElement schema) ||
                schema.ValueKind != JsonValueKind.String ||
                schema.GetString() != "openclaw.doctor.update-phase.v1" ||
                !root.TryGetProperty("result", out JsonElement result) ||
                result.ValueKind != JsonValueKind.String ||
                result.GetString() != "blocked" ||
                !root.TryGetProperty("reason", out JsonElement reason) ||
                reason.ValueKind != JsonValueKind.String)
            {
                return FinishUnderLock(operation, "blocked", "coverage-unverified");
            }
            string blocker = reason.GetString() switch
            {
                "newer-schema" => "newer-schema",
                "mutation-surface-unsupported" => "coverage-unverified",
                _ => "admission-unverified"
            };
            return FinishUnderLock(operation, "blocked", blocker);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            SessionException or SessionProtocol.SessionLaunchException or Mxc.MxcException or
            JsonException or OperationCanceledException)
        {
            log($"Recovery planning failed: {DiagnosticFailure.Describe(exception)}");
            return FinishUnderLock(operation, "failed",
                exception is OperationCanceledException ? "planning-interrupted" : "planning-failed");
        }
    }

    private GatewayRecoveryCommandResult FinishUnderLock(
        GatewayRecoveryOperation operation, string outcome, string reason)
    {
        using ISessionLockHandle journal = Acquire(journalLock, TimeSpan.FromSeconds(30));
        GatewayRecoveryOperation current = store.Read(operation.Id)
            ?? throw new SessionException("The accepted recovery journal disappeared.");
        operation = operation with
        {
            Phase = "finished",
            Outcome = outcome,
            StartRevoked = current.StartRevoked,
            Reason = reason,
            Detail = reason switch
            {
                "coverage-unverified" => "Automatic repair is blocked because complete backup coverage of all mutations cannot be proved. No Doctor repair or gateway restart ran.",
                "newer-schema" => "This state requires a newer compatible OpenClaw package. Doctor repair was not run.",
                "payload-unsupported" => "This payload does not advertise the recovery protocol. Update the installed package; no unknown command was probed.",
                "target-changed" => "The package or session changed. No recovery work was replayed.",
                "lifecycle-busy" => "Another lifecycle operation prevented recovery admission. No Doctor repair or gateway restart ran.",
                _ => "Recovery could not establish safe admission. Collect diagnostics before taking further action."
            },
            UpdatedUtc = _clock.GetUtcNow()
        };
        store.Write(operation);
        return Result("run", operation);
    }

    private static GatewayRecoveryCommandResult Result(string action, GatewayRecoveryOperation operation) =>
        operation.Outcome == "running" && !IsWorkerRunning(operation) ||
        operation.Outcome == "queued" && operation.Reason == "worker-unconfirmed"
            ? new(action, "unknown", operation, "worker-unconfirmed",
                "The worker is not confirmed. Query the same id and preserve its last confirmed steps; do not replay Doctor.")
            : new(action, operation.Outcome, operation, operation.Reason, operation.Detail);

    private static GatewayRecoveryCommandResult Conflict(GatewayRecoveryOperation operation) =>
        new("start", "blocked", operation, "operation-conflict",
            "This operation id already names a different recovery request. Query it before taking further action.");

    private static bool IsWorkerRunning(GatewayRecoveryOperation operation)
    {
        if (operation.WorkerProcessId is not int id || operation.WorkerStartTimeUtc is not { } start)
        {
            return false;
        }
        try
        {
            using Process worker = Process.GetProcessById(id);
            return !worker.HasExited && worker.StartTime.ToUniversalTime() == start;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    private static ISessionLockHandle Acquire(ISessionLock sessionLock, TimeSpan? wait = null) =>
        sessionLock.TryAcquire(wait ?? TimeSpan.Zero)
        ?? throw new SessionException("Another lifecycle operation is using this installation. Query the same recovery id after it finishes.");
}

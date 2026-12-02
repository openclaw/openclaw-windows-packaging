using System.Text.Json;
using System.Text.Json.Serialization;
using OpenClaw.Launcher.Session;

namespace OpenClaw.Launcher.Gateway;

internal sealed record GatewayRecoveryTarget(
    string ApplicationId, string SandboxId, string Generation, string PackageVersion, string ApplicationDirectory);

internal sealed record GatewayRecoveryOperation
{
    public int Version { get; init; } = 1;
    public required string Id { get; init; }
    public required GatewayRecoveryTarget Target { get; init; }
    public bool Restart { get; init; }
    public string Phase { get; init; } = "accepted";
    public string Outcome { get; init; } = "queued";
    public bool StartRevoked { get; init; }
    public bool BackupVerified { get; init; }
    public bool DoctorCompleted { get; init; }
    public bool AdmissionConfirmed { get; init; }
    public bool StartConfirmed { get; init; }
    public string? BackupPath { get; init; }
    public string? Reason { get; init; }
    public string? Detail { get; init; }
    public DateTimeOffset UpdatedUtc { get; init; }
    public int? WorkerProcessId { get; init; }
    public DateTimeOffset? WorkerStartTimeUtc { get; init; }

    [JsonIgnore]
    public bool Terminal => Outcome is "completed" or "blocked" or "failed" or "expired";
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true)]
[JsonSerializable(typeof(GatewayRecoveryOperation))]
internal sealed partial class GatewayRecoveryOperationJsonContext : JsonSerializerContext;

internal sealed class GatewayRecoveryOperationStore(string directory)
{
    private readonly string _directory = Path.GetFullPath(directory);

    public GatewayRecoveryOperation? Read(string id)
    {
        string path = GetPath(id);
        try
        {
            using FileStream file = TrustedPath.OpenRead(_directory, path, protectContents: true);
            GatewayRecoveryOperation operation = JsonSerializer.Deserialize(
                file, GatewayRecoveryOperationJsonContext.Default.GatewayRecoveryOperation)
                ?? throw new SessionException("The recovery journal is empty.");
            if (operation.Version != 1 || operation.Id != id ||
                operation.Target is null ||
                string.IsNullOrWhiteSpace(operation.Target.ApplicationId) ||
                string.IsNullOrWhiteSpace(operation.Target.SandboxId) ||
                string.IsNullOrWhiteSpace(operation.Target.Generation) ||
                string.IsNullOrWhiteSpace(operation.Target.PackageVersion) ||
                string.IsNullOrWhiteSpace(operation.Target.ApplicationDirectory) ||
                operation.Phase is not ("accepted" or "preparing" or "backup" or "doctor" or "admission" or "start" or "finished") ||
                operation.Outcome is not ("queued" or "running" or "completed" or "blocked" or "failed" or "expired"))
            {
                throw new SessionException("The recovery journal has an unsupported or incomplete record. Preserve it and collect diagnostics.");
            }
            return operation;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (JsonException exception)
        {
            throw new SessionException("The recovery journal is unreadable. Preserve it and collect diagnostics.", exception);
        }
    }

    public IReadOnlyList<GatewayRecoveryOperation> ReadAll()
    {
        if (!Directory.Exists(_directory))
        {
            return [];
        }
        TrustedPath.EnsureNoReparsePoints(Path.GetPathRoot(_directory)!, _directory);
        return [.. Directory.EnumerateFiles(_directory, "*.json", SearchOption.TopDirectoryOnly)
            .Select(path => Read(Path.GetFileNameWithoutExtension(path))
                ?? throw new SessionException("The recovery journal changed while it was read."))];
    }

    // Callers hold the journal lock; replacement is atomic for passive readers.
    public void Write(GatewayRecoveryOperation operation)
    {
        string path = GetPath(operation.Id);
        TrustedPath.EnsureNoReparsePoints(Path.GetPathRoot(_directory)!, _directory);
        Directory.CreateDirectory(_directory);
        using TrustedPath.ValidatedDirectory root =
            TrustedPath.TryOpenValidatedDirectory(_directory, expectedIdentity: null)
            ?? throw new SessionException("The recovery journal directory is unsafe.");
        string temporary = Path.Combine(_directory, $".{operation.Id}-{Guid.NewGuid():N}.tmp");
        try
        {
            using (Stream file = TrustedPath.CreateNewPrivate(root, temporary))
            {
                JsonSerializer.Serialize(file, operation,
                    GatewayRecoveryOperationJsonContext.Default.GatewayRecoveryOperation);
                file.Flush();
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            _ = TrustedPath.TryDeleteOwnedEntry(root, temporary, deleteReparsePointLeaf: true);
        }
    }

    private string GetPath(string id) =>
        GatewayLaunchAttempt.IsValid(id)
            ? Path.Combine(_directory, $"{id}.json")
            : throw new SessionException("A recovery operation id must be a nonempty lowercase GUID in N format.");
}

internal sealed record GatewayRecoveryCapability(int Version, int? DoctorUpdatePhaseProtocol, string? Reason)
{
    public bool RepairOperations { get; init; } = true;
    public bool PassiveStatus { get; init; } = true;
    public bool ArtifactPreparation { get; init; } = true;
}

internal static class GatewayRecoveryPayload
{
    public static GatewayRecoveryCapability Read(string? applicationDirectory)
    {
        if (applicationDirectory is null)
        {
            return new(1, null, "payload-unavailable");
        }
        try
        {
            using FileStream file = File.OpenRead(Path.Combine(applicationDirectory, "package.json"));
            using JsonDocument document = JsonDocument.Parse(file);
            bool supported = document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("openclaw", out JsonElement metadata) &&
                metadata.ValueKind == JsonValueKind.Object &&
                metadata.TryGetProperty("doctorUpdatePhaseProtocol", out JsonElement protocol) &&
                protocol.ValueKind == JsonValueKind.Number &&
                protocol.TryGetInt32(out int version) && version == 1;
            return supported ? new(1, 1, null) : new(1, null, "payload-unsupported");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return new(1, null, "payload-metadata-unreadable");
        }
    }
}

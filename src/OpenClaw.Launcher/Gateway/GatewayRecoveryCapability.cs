using System.Text.Json;

namespace OpenClaw.Launcher.Gateway;

internal sealed record GatewayRecoveryCapability(int Version, int? DoctorUpdatePhaseProtocol, string? Reason)
{
    public bool RepairOperations { get; }
    public bool PassiveStatus { get; } = true;
    public bool ArtifactPreparation { get; } = true;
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

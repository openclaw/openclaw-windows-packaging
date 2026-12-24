using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenClaw.SessionProtocol;

public sealed record SessionGatewayStoreVersion(
    [property: JsonRequired, JsonPropertyName("kind")] string Kind,
    [property: JsonRequired, JsonPropertyName("foundVersion")] int FoundVersion,
    [property: JsonRequired, JsonPropertyName("supportedVersion")] int SupportedVersion);

public sealed record SessionGatewayMaintenance(
    [property: JsonRequired, JsonPropertyName("version")] int Version,
    [property: JsonRequired, JsonPropertyName("direction")] string Direction,
    [property: JsonRequired, JsonPropertyName("stores")] IReadOnlyList<SessionGatewayStoreVersion> Stores,
    [property: JsonRequired, JsonPropertyName("action")] string Action);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SessionGatewayMaintenance))]
internal sealed partial class SessionGatewayMaintenanceJsonContext : JsonSerializerContext;

public static class SessionGatewayMaintenanceProtocol
{
    public static SessionGatewayMaintenance ReadReceipt(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("ok", out JsonElement ok) || ok.ValueKind != JsonValueKind.False ||
            !root.TryGetProperty("error", out JsonElement error) || error.ValueKind != JsonValueKind.Object ||
            !error.TryGetProperty("code", out JsonElement code) || code.ValueKind != JsonValueKind.String ||
            code.GetString() != "gateway.maintenance_required" ||
            !error.TryGetProperty("maintenance", out JsonElement maintenance) ||
            maintenance.ValueKind != JsonValueKind.Object)
        {
            throw new SessionLaunchException("The gateway did not return a typed maintenance receipt.");
        }
        SessionGatewayMaintenance result = JsonSerializer.Deserialize(
            maintenance, SessionGatewayMaintenanceJsonContext.Default.SessionGatewayMaintenance)
            ?? throw new SessionLaunchException("The gateway maintenance receipt is empty.");
        Validate(result);
        return result;
    }

    public static void Validate(SessionGatewayMaintenance result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.Version != 1 || result.Direction is not ("older" or "newer" or "unknown") ||
            result.Action is not ("repair" or "upgrade" or "diagnostics") ||
            result.Stores is null || result.Stores.Count > 1024 ||
            result.Stores.Any(store => store is null || store.Kind is not ("agent" or "state") ||
                store.FoundVersion < 0 || store.SupportedVersion < 0) ||
            (result.Direction == "newer" && result.Action != "upgrade") ||
            (result.Direction == "unknown" && result.Action != "diagnostics") ||
            (result.Stores.Any(store => store.FoundVersion > store.SupportedVersion) && result.Direction != "newer") ||
            (result.Direction == "older" && result.Stores.Any(store => store.FoundVersion > store.SupportedVersion)))
        {
            throw new SessionLaunchException("The gateway maintenance receipt is unsupported or inconsistent.");
        }
    }
}

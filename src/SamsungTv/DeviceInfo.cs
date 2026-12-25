using System.Text.Json.Serialization;

namespace SamsungTv;

/// <summary>
/// Response from GET http://{host}:8001/api/v2/
/// Undocumented Samsung endpoint; fields vary by firmware, so everything is nullable.
/// Note the TV returns booleans as strings ("true"), hence the string types.
/// </summary>
public sealed class DeviceInfoResponse
{
    [JsonPropertyName("id")] public string? Id { get; init; }
    [JsonPropertyName("name")] public string? Name { get; init; }
    [JsonPropertyName("version")] public string? Version { get; init; }
    [JsonPropertyName("uri")] public string? Uri { get; init; }
    [JsonPropertyName("device")] public DeviceDetails? Device { get; init; }
}

public sealed class DeviceDetails
{
    [JsonPropertyName("type")] public string? Type { get; init; }
    [JsonPropertyName("model")] public string? Model { get; init; }
    [JsonPropertyName("modelName")] public string? ModelName { get; init; }
    [JsonPropertyName("name")] public string? Name { get; init; }
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("ip")] public string? Ip { get; init; }
    [JsonPropertyName("wifiMac")] public string? WifiMac { get; init; }
    [JsonPropertyName("networkType")] public string? NetworkType { get; init; }
    [JsonPropertyName("resolution")] public string? Resolution { get; init; }
    [JsonPropertyName("countryCode")] public string? CountryCode { get; init; }
    [JsonPropertyName("msfVersion")] public string? MsfVersion { get; init; }
    [JsonPropertyName("developerMode")] public string? DeveloperMode { get; init; }
    [JsonPropertyName("OS")] public string? Os { get; init; }

    public override string ToString() =>
        $"{Name} — {ModelName} ({Model}), {Os}, {NetworkType}, {Resolution}, msf {MsfVersion}";
}

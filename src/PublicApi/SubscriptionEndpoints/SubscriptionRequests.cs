using System.Security.Claims;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Body for subscribe / switch: the handle of the target plan.</summary>
public class PlanHandleBody
{
    [JsonPropertyName("planHandle")] public string? PlanHandle { get; set; }
    // accepted aliases
    [JsonPropertyName("productHandle")] public string? ProductHandle { get; set; }
    [JsonPropertyName("handle")] public string? Handle { get; set; }

    public string Resolve() => PlanHandle ?? ProductHandle ?? Handle ?? string.Empty;
}

public record PlanCommand(ClaimsPrincipal User, string PlanHandle);
public record SubscriptionCommand(ClaimsPrincipal User, int SubscriptionId, string PlanHandle = "");

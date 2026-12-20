using System.Threading;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Plan handle returned by GET /api/subscription-plans. Empty means the default plan.</summary>
    public string? PlanHandle { get; set; }

    [JsonIgnore]
    public string UserKey { get; set; } = string.Empty;

    [JsonIgnore]
    public string Email { get; set; } = string.Empty;

    [JsonIgnore]
    public CancellationToken CancellationToken { get; set; }
}

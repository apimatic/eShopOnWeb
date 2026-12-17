using System.Linq;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// API handle of the plan to subscribe to (for example, "eshop-pro").
    /// </summary>
    public string? PlanHandle { get; set; }

    /// <summary>
    /// Alias for <see cref="PlanHandle"/>.
    /// </summary>
    public string? ProductHandle { get; set; }

    /// <summary>
    /// Alias for <see cref="PlanHandle"/>.
    /// </summary>
    public string? Plan { get; set; }

    /// <summary>
    /// Alias for <see cref="PlanHandle"/>.
    /// </summary>
    public string? Handle { get; set; }

    [JsonIgnore]
    public string? RequestedPlanHandle =>
        new[] { PlanHandle, ProductHandle, Plan, Handle }
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
}

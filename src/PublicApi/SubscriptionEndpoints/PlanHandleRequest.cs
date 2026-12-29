using System.Linq;
namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Body carrying a plan handle. The handle is accepted under any of a few natural names.
/// </summary>
public class PlanHandleRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
    public string? NewPlanHandle { get; set; }
    public string? ProductHandle { get; set; }
    public string? Handle { get; set; }

    public string? Resolve() =>
        new[] { PlanHandle, NewPlanHandle, ProductHandle, Handle }.FirstOrDefault(h => !string.IsNullOrWhiteSpace(h))?.Trim();
}

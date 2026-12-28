namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest
{
    /// <summary>Handle of the plan to subscribe to; omitted => the family's premium (most expensive) plan.</summary>
    public string? PlanHandle { get; set; }
    // Accepted aliases for the same value.
    public string? ProductHandle { get; set; }
    public string? Handle { get; set; }

    public string? EffectiveHandle => FirstNonBlank(PlanHandle, ProductHandle, Handle);

    internal static string? FirstNonBlank(params string?[] values)
    {
        foreach (var v in values)
            if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
        return null;
    }
}

public class SwitchPlanRequest : SubscribeRequest
{
}

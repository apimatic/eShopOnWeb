namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscribable plan (Maxio product) within the configured Maxio product family.
/// </summary>
public class SubscriptionPlanDto
{
    /// <summary>The Maxio product id.</summary>
    public int Id { get; set; }

    /// <summary>Display name of the plan.</summary>
    public string? Name { get; set; }

    /// <summary>Stable API handle of the plan; use this to subscribe.</summary>
    public string? Handle { get; set; }

    /// <summary>Optional description of the plan.</summary>
    public string? Description { get; set; }

    /// <summary>Recurring price in integer cents.</summary>
    public long PriceInCents { get; set; }

    /// <summary>Recurring price formatted as a decimal string (e.g. "299.00").</summary>
    public string FormattedPrice { get; set; } = string.Empty;

    /// <summary>Numeric billing interval (e.g. 1).</summary>
    public int Interval { get; set; }

    /// <summary>Billing interval unit ("month" or "day").</summary>
    public string? IntervalUnit { get; set; }
}
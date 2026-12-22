namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// Everything needed to enroll an eShopOnWeb user in a plan.
/// </summary>
public class SubscriptionRequest
{
    /// <summary>
    /// Stable identifier of the eShopOnWeb user (the account's username / e-mail).
    /// Used to derive the billing-system customer reference, so the same user always
    /// maps to the same customer and never gets a duplicate customer created.
    /// </summary>
    public string UserKey { get; set; } = string.Empty;

    public string? Email { get; set; }

    public string? FirstName { get; set; }

    public string? LastName { get; set; }

    /// <summary>
    /// Handle of the plan to subscribe to. When not supplied, <see cref="DefaultPlanHandle"/> is used.
    /// </summary>
    public string? PlanHandle { get; set; }

    /// <summary>
    /// Plan used when the caller does not pick one explicitly. This is the default
    /// subscribe target of the demo catalog seeded in the sandbox (the "Pro Plan").
    /// Callers targeting a different catalog should always pass <see cref="PlanHandle"/>
    /// explicitly (see GET /api/subscription-plans for available handles).
    /// </summary>
    public const string DefaultPlanHandle = "eshop-pro";
}
namespace Microsoft.eShopWeb.ApplicationCore.Models;

/// <summary>The eShopOnWeb view of a Maxio subscription, including billing confirmation fields.</summary>
public sealed record SubscriptionView(
    string UserId,
    string PlanHandle,
    string PlanName,
    int PriceInCents,
    string State,
    DateTimeOffset? NextBillingAt,
    long MaxioCustomerId,
    long MaxioSubscriptionId,
    string Reference,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc);

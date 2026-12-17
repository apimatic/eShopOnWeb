using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Persists the mapping between an eShopOnWeb user and their Maxio customer/subscription records.
/// </summary>
public class UserSubscription : BaseEntity
{
    public string UserId { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public int MaxioCustomerId { get; set; }
    public string MaxioCustomerReference { get; set; } = string.Empty;
    public int MaxioSubscriptionId { get; set; }
    public string MaxioSubscriptionReference { get; set; } = string.Empty;
    public string ProductHandle { get; set; } = string.Empty;
    public string ProductName { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public long PriceInCents { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}

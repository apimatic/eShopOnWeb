using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// Local idempotency record for a subscription creation request. Maxio remains the billing
/// system of record; this stores only the account-to-Maxio mapping and request state.
/// </summary>
public class MaxioSubscriptionEnrollment
{
    public int Id { get; set; }

    public string UserId { get; set; } = string.Empty;

    public string ProductHandle { get; set; } = string.Empty;

    public string MaxioSubscriptionReference { get; set; } = string.Empty;

    public int? MaxioSubscriptionId { get; set; }

    public DateTime CreatedAtUtc { get; set; }
}

using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class BillingSubscriptionClaim
{
    public int Id { get; set; }

    public required string UserId { get; set; }

    public required string ProductHandle { get; set; }

    public required string SubscriptionReference { get; set; }

    public int? MaxioSubscriptionId { get; set; }

    public bool Completed { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

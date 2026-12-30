using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class BillingCustomerClaim
{
    public required string UserId { get; set; }

    public required string CustomerReference { get; set; }

    public int? MaxioCustomerId { get; set; }

    public bool Completed { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

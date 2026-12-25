using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class MaxioCustomerLink
{
    public string UserId { get; set; } = string.Empty;

    public string Reference { get; set; } = string.Empty;

    public int? CustomerId { get; set; }

    public int Revision { get; set; }

    public string State { get; set; } = MaxioClaimStates.Pending;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

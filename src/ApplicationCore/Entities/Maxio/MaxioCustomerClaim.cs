using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Maxio;

public class MaxioCustomerClaim
{
    public string Reference { get; set; } = string.Empty;

    public int? MaxioCustomerId { get; set; }

    public MaxioClaimStatus Status { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

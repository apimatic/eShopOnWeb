using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim that reserves the right to create one Maxio customer for an eShopOnWeb user.
/// The primary key is the eShopOnWeb user id, so the store itself refuses a second claim.
/// </summary>
public class MaxioCustomerClaim
{
    public string Id { get; set; } = string.Empty;

    public string Reference { get; set; } = string.Empty;

    public int? CustomerId { get; set; }

    public string Status { get; set; } = MaxioCustomerClaimStatus.Pending;

    public DateTimeOffset CreatedAtUtc { get; set; }

    public DateTimeOffset UpdatedAtUtc { get; set; }
}

public static class MaxioCustomerClaimStatus
{
    public const string Pending = "Pending";
    public const string Ready = "Ready";
}

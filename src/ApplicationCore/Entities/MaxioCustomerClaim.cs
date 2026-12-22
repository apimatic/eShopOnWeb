using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Duplicate-claim row for the Maxio <c>CreateCustomer</c> write.
/// The primary key is the eShopOnWeb user id (the JWT <c>ClaimTypes.Name</c> value),
/// so the store refuses a second concurrent claim before any Maxio call is made.
/// The row records the resulting Maxio customer id once the create settles.
/// </summary>
public class MaxioCustomerClaim
{
    public string UserId { get; set; } = null!;

    public int? MaxioCustomerId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}
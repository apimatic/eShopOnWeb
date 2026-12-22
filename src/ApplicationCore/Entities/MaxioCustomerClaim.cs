using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Duplicate-prevention claim for creating a Maxio customer on behalf of an eShopOnWeb user.
/// The primary key IS the claim: the app-derived Maxio customer reference. Saving this row
/// BEFORE the CreateCustomer SDK call is what stops a second concurrent caller (double-click)
/// from reaching the provider; the row is released when the provider refuses the call.
/// </summary>
public class MaxioCustomerClaim
{
    /// <summary>
    /// The app-derived Maxio customer reference (deterministic from the JWT username).
    /// Primary key — the store refuses a second claim with the same key.
    /// </summary>
    public string ClaimKey { get; set; } = string.Empty;

    /// <summary>
    /// Maxio customer id, recorded after a successful (or settled) CreateCustomer call.
    /// </summary>
    public int? MaxioCustomerId { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; }
}
using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

/// <summary>
/// Links an eShopOnWeb user to their Maxio Advanced Billing customer.
/// The primary key is the eShopOnWeb user id (the JWT name claim), so inserting a
/// second row for the same user is refused by the store — that conflict is the
/// duplicate-prevention claim taken before the Maxio CreateCustomer call.
/// </summary>
public class MaxioCustomerLink : IAggregateRoot
{
    /// <summary>
    /// eShopOnWeb user id (JWT name claim / user name). Primary key.
    /// </summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>
    /// Deterministic Maxio customer reference derived from the user id.
    /// Maxio enforces reference uniqueness server-side, which lets an ambiguous
    /// CreateCustomer call be settled by re-reading the customer by this reference.
    /// </summary>
    public string Reference { get; set; } = string.Empty;

    /// <summary>
    /// The Maxio customer id, recorded once the provider has confirmed creation.
    /// Null while a creation is claimed-but-not-yet-confirmed.
    /// </summary>
    public int? MaxioCustomerId { get; set; }

    public DateTime CreatedUtc { get; set; }
}
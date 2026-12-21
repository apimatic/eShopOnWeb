using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Application-side claim linking an eShopOnWeb user to the Maxio customer created for them.
/// The primary key (UserId — the JWT ClaimTypes.Name value) is the duplicate-prevention claim:
/// the store refuses a second claim for the same user before any Maxio call is made, so a
/// double-click can never create two customers. MaxioCustomerId stays null while the customer
/// leg is in flight or its outcome is unknown (see the Maxio settlement logic in
/// MaxioSubscriptionService); it is set once the Maxio customer id is known.
/// </summary>
public class MaxioCustomerClaim : IAggregateRoot
{
    public string UserId { get; set; }

    public int? MaxioCustomerId { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    public DateTime UpdatedAtUtc { get; set; }
}
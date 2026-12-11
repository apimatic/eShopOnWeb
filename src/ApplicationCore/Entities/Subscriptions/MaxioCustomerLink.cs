using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Subscriptions;

public enum LinkStatus
{
    /// <summary>Claim taken; the Maxio write has not been confirmed (in flight or outcome unknown).</summary>
    Pending = 0,
    /// <summary>The Maxio entity exists and its id is recorded.</summary>
    Ready = 1
}

/// <summary>
/// Maps an eShopOnWeb user to its Maxio customer. The primary key (<see cref="UserKey"/>) is the
/// duplicate-prevention claim: the store refuses a second insert for the same user.
/// </summary>
public class MaxioCustomerLink
{
    public string UserKey { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public int? MaxioCustomerId { get; set; }
    public LinkStatus Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

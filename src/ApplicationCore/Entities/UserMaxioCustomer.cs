using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Maps an eShopOnWeb user to their Maxio customer. The row is also the idempotency CLAIM for the
/// ensure-customer write: it is inserted (and committed) BEFORE the Maxio CreateCustomer call, and the
/// store's primary key on <see cref="UserId"/> refuses a second concurrent claim.
/// While <see cref="MaxioCustomerId"/> is null the outcome is unknown (the write may still have landed);
/// it is settled by re-reading Maxio with the deterministic <see cref="Reference"/>.
/// </summary>
public class UserMaxioCustomer
{
    public string UserId { get; private set; }

    /// <summary>Deterministic reference sent to Maxio (eshop-user-{userId}); server-enforced unique per customer.</summary>
    public string Reference { get; private set; }

    /// <summary>The Maxio customer id, recorded once the provider has confirmed it. Null while the outcome is unknown.</summary>
    public int? MaxioCustomerId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

#pragma warning disable CS8618 // Required by Entity Framework
    public UserMaxioCustomer()
    {
    }
#pragma warning restore CS8618

    public UserMaxioCustomer(string userId, string reference)
    {
        UserId = userId;
        Reference = reference;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public void SetMaxioCustomerId(int maxioCustomerId)
    {
        MaxioCustomerId = maxioCustomerId;
    }
}
using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// A claim on a payment operation, keyed by a deterministic string (e.g. "settle:42"). The key is the primary key,
/// so the store itself refuses a second claim for the same operation — this is what stops a double-click or two
/// racing operators from reaching the payment provider twice.
/// </summary>
public class PaymentClaim : IAggregateRoot
{
    public string Key { get; private set; }
    public DateTimeOffset ClaimedAt { get; private set; }
    /// <summary>When set, the claim is a lease: a crashed holder's claim may be taken over after this time.</summary>
    public DateTimeOffset? ExpiresAt { get; private set; }

    #pragma warning disable CS8618 // Required by Entity Framework
    private PaymentClaim() { }

    public PaymentClaim(string key, DateTimeOffset now, TimeSpan? lease)
    {
        Guard.Against.NullOrEmpty(key, nameof(key));
        Key = key;
        ClaimedAt = now;
        ExpiresAt = lease is null ? null : now + lease.Value;
    }

    public bool IsExpired(DateTimeOffset now) => ExpiresAt is not null && ExpiresAt <= now;
}

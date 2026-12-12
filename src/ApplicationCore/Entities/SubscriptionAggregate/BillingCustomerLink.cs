using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// Links an eShopOnWeb user to their customer record at the external billing system. The primary
/// key is <see cref="UserReference"/>, so only one request at a time can be setting the customer up.
/// </summary>
public class BillingCustomerLink : IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private BillingCustomerLink() { }
    #pragma warning restore CS8618

    public BillingCustomerLink(string userReference, DateTimeOffset now)
    {
        UserReference = Guard.Against.NullOrWhiteSpace(userReference, nameof(userReference));
        ClaimedAt = now;
        UpdatedAt = now;
        ConcurrencyStamp = Guid.NewGuid().ToString("N");
    }

    public string UserReference { get; private set; }
    public int? ExternalCustomerId { get; private set; }
    public DateTimeOffset ClaimedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public string ConcurrencyStamp { get; private set; }

    public bool IsComplete => ExternalCustomerId.HasValue;

    public bool IsStale(DateTimeOffset now, TimeSpan ttl) => !IsComplete && now - UpdatedAt > ttl;

    public void Complete(int externalCustomerId, DateTimeOffset now)
    {
        ExternalCustomerId = externalCustomerId;
        UpdatedAt = now;
        ConcurrencyStamp = Guid.NewGuid().ToString("N");
    }
}

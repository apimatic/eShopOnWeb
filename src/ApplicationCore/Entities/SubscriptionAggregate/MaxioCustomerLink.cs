using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

public enum LinkStatus { Claimed = 0, Linked = 1, Unknown = 2 }

/// <summary>
/// Links an eShopOnWeb user (by username) to a Maxio customer. The row's primary key doubles as the
/// duplicate-prevention claim: it is inserted BEFORE the Maxio customer is created.
/// </summary>
public class MaxioCustomerLink : IAggregateRoot
{
    public string Username { get; private set; }
    public string Reference { get; private set; }
    public int? MaxioCustomerId { get; private set; }
    public LinkStatus Status { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

#pragma warning disable CS8618 // Required by Entity Framework
    private MaxioCustomerLink() { }

    public MaxioCustomerLink(string username, string reference)
    {
        Username = Guard.Against.NullOrEmpty(username);
        Reference = Guard.Against.NullOrEmpty(reference);
        Status = LinkStatus.Claimed;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkLinked(int maxioCustomerId)
    {
        MaxioCustomerId = maxioCustomerId;
        Status = LinkStatus.Linked;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkUnknown()
    {
        Status = LinkStatus.Unknown;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}

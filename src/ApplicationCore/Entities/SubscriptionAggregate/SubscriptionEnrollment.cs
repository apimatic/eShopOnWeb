using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

public enum EnrollmentStatus { Claimed = 0, Active = 1, Unknown = 2 }

/// <summary>
/// One subscription of a user to a plan. The composite primary key (Username, PlanHandle) is the
/// duplicate-prevention claim, inserted BEFORE the Maxio subscription is created.
/// </summary>
public class SubscriptionEnrollment : IAggregateRoot
{
    public string Username { get; private set; }
    public string PlanHandle { get; private set; }
    public string Reference { get; private set; }
    public int? MaxioSubscriptionId { get; private set; }
    public EnrollmentStatus Status { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

#pragma warning disable CS8618 // Required by Entity Framework
    private SubscriptionEnrollment() { }

    public SubscriptionEnrollment(string username, string planHandle, string reference)
    {
        Username = Guard.Against.NullOrEmpty(username);
        PlanHandle = Guard.Against.NullOrEmpty(planHandle);
        Reference = Guard.Against.NullOrEmpty(reference);
        Status = EnrollmentStatus.Claimed;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkActive(int maxioSubscriptionId)
    {
        MaxioSubscriptionId = maxioSubscriptionId;
        Status = EnrollmentStatus.Active;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkUnknown()
    {
        Status = EnrollmentStatus.Unknown;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}

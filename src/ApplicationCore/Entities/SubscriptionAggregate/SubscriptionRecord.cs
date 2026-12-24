using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

public enum SubscriptionRecordStatus
{
    Pending = 0,
    Completed = 1,
    Unknown = 2
}

/// <summary>
/// App-owned claim and snapshot of a Maxio subscription. The deterministic
/// primary key (user + plan) is the atomic duplicate guard: the second
/// concurrent insert is rejected by the store before it can reach Maxio.
/// </summary>
public class SubscriptionRecord
{
    private SubscriptionRecord() { } // Required by Entity Framework

    public SubscriptionRecord(string userId, string planHandle, string reference)
    {
        UserId = userId;
        PlanHandle = planHandle;
        Reference = reference;
        Id = BuildId(userId, planHandle);
        Status = SubscriptionRecordStatus.Pending;
        CreatedAtUtc = DateTimeOffset.UtcNow;
        UpdatedAtUtc = CreatedAtUtc;
    }

    public static string BuildId(string userId, string planHandle) =>
        $"subscription:{userId}:{planHandle.Trim().ToLowerInvariant()}";

    public string Id { get; private set; } = string.Empty;
    public string UserId { get; private set; } = string.Empty;
    public string PlanHandle { get; private set; } = string.Empty;
    public string Reference { get; private set; } = string.Empty;
    public int? MaxioSubscriptionId { get; private set; }
    public int? MaxioCustomerId { get; private set; }
    public string PlanName { get; private set; } = string.Empty;
    public long PriceInCents { get; private set; }
    public string? Currency { get; private set; }
    public string State { get; private set; } = string.Empty;
    public DateTimeOffset? NextBillingDateUtc { get; private set; }
    public DateTimeOffset? NextAssessmentAtUtc { get; private set; }
    public DateTimeOffset? ActivatedAtUtc { get; private set; }
    public DateTimeOffset? ExpiresAtUtc { get; private set; }
    public SubscriptionRecordStatus Status { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public void Complete(
        int maxioSubscriptionId,
        int maxioCustomerId,
        string planName,
        long priceInCents,
        string? currency,
        string state,
        DateTimeOffset? nextBillingDateUtc,
        DateTimeOffset? nextAssessmentAtUtc,
        DateTimeOffset? activatedAtUtc,
        DateTimeOffset? expiresAtUtc)
    {
        MaxioSubscriptionId = maxioSubscriptionId;
        MaxioCustomerId = maxioCustomerId;
        PlanName = planName;
        PriceInCents = priceInCents;
        Currency = currency;
        State = state;
        NextBillingDateUtc = nextBillingDateUtc;
        NextAssessmentAtUtc = nextAssessmentAtUtc;
        ActivatedAtUtc = activatedAtUtc;
        ExpiresAtUtc = expiresAtUtc;
        Status = SubscriptionRecordStatus.Completed;
        UpdatedAtUtc = DateTimeOffset.UtcNow;
    }

    public void MarkUnknown()
    {
        Status = SubscriptionRecordStatus.Unknown;
        UpdatedAtUtc = DateTimeOffset.UtcNow;
    }
}
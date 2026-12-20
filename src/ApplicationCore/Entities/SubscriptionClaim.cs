using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken before an externally visible Maxio write. The primary key is what
/// rejects a concurrent double-submit; the row also records the provider id once the
/// write has settled so later requests can reuse it.
/// </summary>
public class SubscriptionClaim
{
    public const string Pending = "pending";
    public const string Completed = "completed";
    public const string Unknown = "unknown";

    private SubscriptionClaim() { }

    public SubscriptionClaim(string key, string userKey, string? planHandle)
    {
        Key = key ?? throw new ArgumentNullException(nameof(key));
        UserKey = userKey ?? throw new ArgumentNullException(nameof(userKey));
        PlanHandle = planHandle;
        Status = Pending;
        CreatedAtUtc = DateTimeOffset.UtcNow;
        UpdatedAtUtc = CreatedAtUtc;
    }

    public string Key { get; private set; } = null!;
    public string UserKey { get; private set; } = null!;
    public string? PlanHandle { get; private set; }
    public int? MaxioCustomerId { get; private set; }
    public int? MaxioSubscriptionId { get; private set; }
    public string Status { get; private set; } = Pending;
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public void CompleteCustomer(int customerId)
    {
        MaxioCustomerId = customerId;
        Status = Completed;
        Touch();
    }

    public void CompleteSubscription(int subscriptionId)
    {
        MaxioSubscriptionId = subscriptionId;
        Status = Completed;
        Touch();
    }

    public void MarkUnknown()
    {
        Status = Unknown;
        Touch();
    }

    private void Touch() => UpdatedAtUtc = DateTimeOffset.UtcNow;
}

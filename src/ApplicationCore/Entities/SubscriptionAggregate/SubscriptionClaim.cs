using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

public enum SubscriptionClaimState
{
    /// <summary>A request is working on this write right now.</summary>
    Pending = 0,

    /// <summary>The write succeeded.</summary>
    Completed = 1,

    /// <summary>The write was sent and we could not learn whether the billing system applied it.</summary>
    Unknown = 2
}

/// <summary>
/// Reserves one billing write. The key is the primary key, so the data store refuses a second
/// request for the same write before it can reach the billing system.
/// </summary>
public class SubscriptionClaim
{
    // A claim still Pending after this long was abandoned (crash, lost process). Must stay well
    // above the longest time a request can spend on a billing write.
    public static readonly TimeSpan SettleWindow = TimeSpan.FromMinutes(2);

    public const int KeyMaxLength = 450;

    #pragma warning disable CS8618 // Required by Entity Framework
    private SubscriptionClaim() { }
    #pragma warning restore CS8618

    public SubscriptionClaim(string key, string providerReference)
    {
        Key = key;
        ProviderReference = providerReference;
        State = SubscriptionClaimState.Pending;
        UpdatedAt = DateTimeOffset.UtcNow;
        Version = Guid.NewGuid();
    }

    public string Key { get; private set; }

    /// <summary>The reference sent to the billing system with the write, used to find it again.</summary>
    public string ProviderReference { get; private set; }

    public int? ProviderSubscriptionId { get; private set; }

    public SubscriptionClaimState State { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Concurrency token: only one request can take over an existing claim.</summary>
    public Guid Version { get; private set; }

    public bool IsRecent => DateTimeOffset.UtcNow - UpdatedAt < SettleWindow;

    public bool IsInProgress => State == SubscriptionClaimState.Pending && IsRecent;

    public void Complete(int providerSubscriptionId)
    {
        ProviderSubscriptionId = providerSubscriptionId;
        MoveTo(SubscriptionClaimState.Completed);
    }

    public void MarkUnknown() => MoveTo(SubscriptionClaimState.Unknown);

    public void Restart(string providerReference)
    {
        ProviderReference = providerReference;
        ProviderSubscriptionId = null;
        MoveTo(SubscriptionClaimState.Pending);
    }

    private void MoveTo(SubscriptionClaimState state)
    {
        State = state;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>Called by the store when it saves a change.</summary>
    public void RenewVersion() => Version = Guid.NewGuid();
}

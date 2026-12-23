using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// A short-lived, exclusive claim on one billing write (creating a customer, or a subscription to one plan).
/// The primary key is what stops two concurrent requests from both calling the billing provider.
/// A claim is removed once its outcome is known, and kept (as <see cref="BillingClaimStatus.Unknown"/>)
/// when it is not, so that the next attempt settles it before writing again.
/// </summary>
public class BillingClaim
{
    public const int KeyMaxLength = 450;
    public const int TokenMaxLength = 64;

#pragma warning disable CS8618 // Required by Entity Framework
    private BillingClaim() { }
#pragma warning restore CS8618

    public BillingClaim(string key, string token, DateTimeOffset createdAt)
    {
        Key = key;
        Token = token;
        CreatedAt = createdAt;
        Status = BillingClaimStatus.Pending;
    }

    /// <summary>What is being claimed. Primary key.</summary>
    public string Key { get; private set; }

    /// <summary>
    /// Identifies this particular attempt. For a subscription it is also the reference sent to the billing
    /// provider, so an attempt with a lost response can be looked up again.
    /// </summary>
    public string Token { get; private set; }

    public BillingClaimStatus Status { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public void MarkOutcomeUnknown() => Status = BillingClaimStatus.Unknown;
}

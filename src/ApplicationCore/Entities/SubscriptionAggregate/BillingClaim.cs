using System;
using System.Security.Cryptography;
using System.Text;
using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

public enum BillingClaimStatus
{
    Pending = 0,
    Completed = 1
}

/// <summary>
/// Reserves a billing write before it is sent to the billing provider. The key is the primary key,
/// so the store itself refuses a second, concurrent attempt at the same write.
/// </summary>
public class BillingClaim
{
    public const int KeyMaxLength = 450;

    public string Key { get; private set; }

    /// <summary>
    /// Identifies this attempt. It is sent to the provider as the record's reference, so an attempt
    /// with an unknown outcome can be looked up again.
    /// </summary>
    public string AttemptReference { get; private set; }

    public BillingClaimStatus Status { get; private set; }

    public int? SubscriptionId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    #pragma warning disable CS8618 // Required by Entity Framework
    private BillingClaim() { }

    private BillingClaim(string key, DateTimeOffset createdAt)
    {
        Guard.Against.NullOrWhiteSpace(key, nameof(key));
        Guard.Against.OutOfRange(key.Length, nameof(key), 1, KeyMaxLength);

        Key = key;
        AttemptReference = $"eshop-{Guid.NewGuid():N}";
        CreatedAt = createdAt;
    }

    public static BillingClaim ForCustomer(string customerReference, DateTimeOffset now) =>
        new($"customer:{Hash(customerReference)}", now);

    public static BillingClaim ForSubscription(string customerReference, string planHandle, DateTimeOffset now) =>
        new($"subscription:{Hash(customerReference)}:{planHandle.ToLowerInvariant()}", now);

    // The reference identifies a person, and a refused insert writes the key to the error log.
    private static string Hash(string customerReference) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(customerReference)));

    public void Complete(int? subscriptionId)
    {
        Status = BillingClaimStatus.Completed;
        SubscriptionId = subscriptionId;
    }
}

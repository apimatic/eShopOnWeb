using System;
using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The eShopOnWeb user on whose behalf billing operations are performed.
/// </summary>
public class Subscriber
{
    public Subscriber(string userName, string email)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));
        Guard.Against.NullOrWhiteSpace(email, nameof(email));

        UserName = userName;
        Email = email;
        // The user name is what baskets and orders are keyed on too. The Identity user id is not usable here:
        // it is regenerated whenever the in-memory database is, which would orphan the billing customer.
        BillingReference = $"eshoponweb:{userName.Trim().ToLowerInvariant()}";
    }

    public string UserName { get; }
    public string Email { get; }

    /// <summary>Deterministic, unique key of this user's customer record in the billing system.</summary>
    public string BillingReference { get; }

    /// <summary>
    /// Key of the user's <paramref name="sequence"/>-th enrollment in a plan. Being deterministic, two racing
    /// requests ask for the same key, and the billing system accepts only one of them.
    /// </summary>
    public string SubscriptionReference(string planHandle, int sequence) =>
        $"{BillingReference}:{planHandle.ToLowerInvariant()}:{sequence}";
}

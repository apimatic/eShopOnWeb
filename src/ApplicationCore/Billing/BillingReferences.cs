using System;
using System.Globalization;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// Builds the deterministic keys ("references") under which this application's shoppers and
/// subscriptions are stored in the billing system.
/// </summary>
/// <remarks>
/// The billing system enforces uniqueness of references, which is what makes subscribing
/// idempotent across retries, restarts and application instances: two requests for the same
/// shopper and plan always derive the same keys, so only one of them can create anything.
/// The keys are derived from the user name - the one identity carried by the API token, and
/// the buyer key the rest of eShopOnWeb uses - rather than from the identity store's user id,
/// which is regenerated whenever the store is re-seeded.
/// </remarks>
public static class BillingReferences
{
    private const string Prefix = "eshop:";
    private const char Separator = ':';

    public static string ForCustomer(string userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("A user name is required to derive a billing reference.", nameof(userName));
        }

        return Prefix + userName.Trim().ToLowerInvariant();
    }

    /// <param name="generation">1 for the shopper's first subscription to the plan, 2 for the re-subscription after that one ended, and so on.</param>
    public static string ForSubscription(string customerReference, string planHandle, int generation)
    {
        return string.Concat(
            SubscriptionPrefix(customerReference, planHandle),
            generation.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Returns the generation encoded in <paramref name="subscriptionReference"/> when it was
    /// issued by <see cref="ForSubscription"/> for this customer and plan, otherwise null.
    /// </summary>
    public static int? GenerationOf(string? subscriptionReference, string customerReference, string planHandle)
    {
        if (subscriptionReference is null)
        {
            return null;
        }

        var prefix = SubscriptionPrefix(customerReference, planHandle);
        if (!subscriptionReference.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return int.TryParse(subscriptionReference.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var generation)
            ? generation
            : null;
    }

    private static string SubscriptionPrefix(string customerReference, string planHandle)
    {
        return string.Concat(customerReference, Separator.ToString(), planHandle.Trim().ToLowerInvariant(), Separator.ToString());
    }
}

using Ardalis.GuardClauses;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The eShopOnWeb user on whose behalf a subscription operation runs.
/// </summary>
public sealed record Subscriber
{
    public Subscriber(string reference, string email, string? firstName = null, string? lastName = null)
    {
        Reference = Guard.Against.NullOrWhiteSpace(reference, nameof(reference));
        Email = Guard.Against.NullOrWhiteSpace(email, nameof(email));
        FirstName = string.IsNullOrWhiteSpace(firstName) ? null : firstName.Trim();
        LastName = string.IsNullOrWhiteSpace(lastName) ? null : lastName.Trim();
    }

    /// <summary>
    /// Stable identifier of the eShopOnWeb user. It is stored on the billing-system customer and is
    /// the only link between the two systems, so it must never change for a given user.
    /// </summary>
    public string Reference { get; }

    public string Email { get; }

    public string? FirstName { get; }

    public string? LastName { get; }
}

/// <summary>
/// A customer record in the billing system.
/// </summary>
public sealed record BillingCustomer(string Id, string? Reference, string? Email);

/// <summary>
/// Details needed to create a customer in the billing system.
/// </summary>
public sealed record NewBillingCustomer(string Reference, string Email, string FirstName, string LastName);

/// <summary>
/// Outcome of a subscribe request.
/// </summary>
/// <param name="Subscription">The subscription the user now holds on the requested plan.</param>
/// <param name="Created">
/// True when this request created the subscription; false when the user already held a live
/// subscription to the plan and that one is being returned (idempotent replay).
/// </param>
public sealed record SubscribeResult(BillingSubscription Subscription, bool Created);

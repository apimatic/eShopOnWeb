using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Thin transport over the Maxio (Advanced Billing) REST API.
/// Every method speaks the documented Maxio contract: HTTP Basic authentication with the site
/// API key as the username, <c>.json</c> resource paths, and JSON request/response bodies.
/// </summary>
public interface IMaxioClient
{
    /// <summary>Lists the plans (products) that belong to a product family.</summary>
    Task<IReadOnlyList<MaxioPlan>> GetPlansAsync(string productFamilyReference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Looks a customer up by the app-supplied reference. Returns <c>null</c> when no customer
    /// carries that reference, which is how the caller learns it must create one.
    /// </summary>
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>Creates a customer. <paramref name="uniquenessToken"/> makes a retried request safe.</summary>
    Task<MaxioCustomer> CreateCustomerAsync(CustomerDraft draft, string uniquenessToken, CancellationToken cancellationToken = default);

    /// <summary>Lists every subscription belonging to a customer.</summary>
    Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    /// <summary>Creates a subscription. <paramref name="uniquenessToken"/> makes a retried request safe.</summary>
    Task<MaxioSubscription> CreateSubscriptionAsync(SubscriptionDraft draft, string uniquenessToken, CancellationToken cancellationToken = default);
}

/// <summary>The fields eShopOnWeb sends when creating a Maxio customer.</summary>
public class CustomerDraft
{
    public required string Reference { get; init; }
    public required string Email { get; init; }
    public string? FirstName { get; init; }
    public string? LastName { get; init; }
}

/// <summary>The fields eShopOnWeb sends when creating a Maxio subscription.</summary>
public class SubscriptionDraft
{
    /// <summary>Handle of the plan (product) to subscribe to.</summary>
    public required string ProductHandle { get; init; }

    /// <summary>Reference of the existing Maxio customer to enroll.</summary>
    public required string CustomerReference { get; init; }

    /// <summary>App-supplied reference for the subscription itself.</summary>
    public string? Reference { get; init; }

    /// <summary>
    /// How Maxio collects payment for the subscription: <c>remittance</c>, <c>automatic</c> or
    /// <c>prepaid</c>. Omit it to let Maxio apply the site default.
    /// </summary>
    public string? PaymentCollectionMethod { get; init; }
}
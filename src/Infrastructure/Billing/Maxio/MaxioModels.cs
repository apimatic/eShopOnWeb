using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// A customer record in Maxio.
/// </summary>
public class MaxioCustomer
{
    public int Id { get; set; }

    /// <summary>
    /// Unique identifier supplied by the integrating application. Maxio enforces
    /// at most one customer per reference value.
    /// </summary>
    public string? Reference { get; set; }

    public string? FirstName { get; set; }

    public string? LastName { get; set; }

    public string? Email { get; set; }

    public string? Organization { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    public DateTimeOffset? UpdatedAt { get; set; }
}

/// <summary>
/// Payload for creating a Maxio customer (POST /customers.json, "customer" object).
/// </summary>
public class MaxioCustomerCreateRequest
{
    public string FirstName { get; set; } = string.Empty;

    public string LastName { get; set; } = string.Empty;

    public string Email { get; set; } = string.Empty;

    public string? Reference { get; set; }

    public string? Organization { get; set; }
}

/// <summary>
/// A billable product in Maxio (a subscription "plan" in eShopOnWeb terms).
/// </summary>
public class MaxioProduct
{
    public int Id { get; set; }

    public string? Name { get; set; }

    public string? Handle { get; set; }

    public string? Description { get; set; }

    /// <summary>
    /// Recurring price in the smallest currency unit (cents).
    /// </summary>
    public long PriceInCents { get; set; }

    public int Interval { get; set; }

    public string? IntervalUnit { get; set; }

    public bool RequireCreditCard { get; set; }

    public bool Taxable { get; set; }

    public DateTimeOffset? ArchivedAt { get; set; }
}

/// <summary>
/// A subscription in Maxio.
/// </summary>
public class MaxioSubscription
{
    public int Id { get; set; }

    /// <summary>
    /// Lifecycle state: active, trialing, pending, assessing, past_due, soft_failure,
    /// unpaid, canceled, expired, failed_to_create, on_hold, suspended, trial_ended, awaiting_signup.
    /// </summary>
    public string? State { get; set; }

    public long BalanceInCents { get; set; }

    /// <summary>
    /// Recurring amount actually billed for this subscription (cents).
    /// </summary>
    public long ProductPriceInCents { get; set; }

    /// <summary>
    /// End of the current recurring period — the next scheduled billing date.
    /// </summary>
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    /// <summary>
    /// When payment capture will be (or was last) attempted; usually tracks
    /// <see cref="CurrentPeriodEndsAt"/> but diverges when a renewal payment is retried.
    /// </summary>
    public DateTimeOffset? NextAssessmentAt { get; set; }

    public DateTimeOffset? ActivatedAt { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }

    public DateTimeOffset? CanceledAt { get; set; }

    public string? CancellationMessage { get; set; }

    public MaxioCustomer? Customer { get; set; }

    public MaxioProduct? Product { get; set; }
}

/// <summary>
/// Payload for creating a Maxio subscription (POST /subscriptions.json, "subscription" object).
/// </summary>
public class MaxioSubscriptionCreateRequest
{
    public int CustomerId { get; set; }

    public string ProductHandle { get; set; } = string.Empty;

    /// <summary>
    /// Optional payment collection method (e.g. "invoice"). When omitted, the site default applies.
    /// </summary>
    public string? PaymentCollectionMethod { get; set; }
}

/// <summary>
/// Abstraction over the Maxio Billing API endpoints used by subscription billing.
/// Implemented by <see cref="MaxioClient"/>; swappable for tests and other billing backends.
/// </summary>
public interface IMaxioBillingApi
{
    /// <summary>
    /// GET /customers/lookup.json?reference={reference}
    /// Returns null when no customer with the reference exists (HTTP 404).
    /// </summary>
    Task<MaxioCustomer?> LookupCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// POST /customers.json. Throws <see cref="MaxioApiException"/> (422) when the
    /// reference is already taken.
    /// </summary>
    Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerCreateRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /customers/{customerId}/subscriptions.json
    /// </summary>
    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default);

    /// <summary>
    /// POST /subscriptions.json. When <paramref name="uniquenessToken"/> is supplied it is
    /// sent as the top-level uniqueness_token so repeated submissions of the same logical
    /// operation are rejected with HTTP 409 (see Maxio duplicate prevention).
    /// Throws <see cref="MaxioDuplicateSubmissionException"/> on 409.
    /// </summary>
    Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionCreateRequest request, string? uniquenessToken, CancellationToken cancellationToken = default);

    /// <summary>
    /// GET /product_families/handle:{productFamilyHandle}/products.json
    /// </summary>
    Task<IReadOnlyList<MaxioProduct>> ListProductsForFamilyAsync(string productFamilyHandle, CancellationToken cancellationToken = default);
}
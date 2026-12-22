using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// A Maxio product (plan) as returned by the Advanced Billing API.
/// Only the fields required by the eShopOnWeb subscription flow are modeled; unknown fields are ignored.
/// </summary>
public class MaxioProduct
{
    public long Id { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public int Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public bool RequestCreditCard { get; set; }
    public bool RequireCreditCard { get; set; }
    public long? InitialChargeInCents { get; set; }
    public int? TrialInterval { get; set; }
    public string? ExpirationIntervalUnit { get; set; }
    public bool Taxable { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
}

/// <summary>
/// A Maxio customer as returned by the Advanced Billing API.
/// </summary>
public class MaxioCustomer
{
    public long Id { get; set; }

    /// <summary>
    /// Application-supplied unique identifier. eShopOnWeb stores its user id here so that
    /// customers can be found idempotently via GET /customers/lookup.json?reference=...
    /// </summary>
    public string? Reference { get; set; }

    public string? Email { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Organization { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
}

/// <summary>
/// A Maxio subscription as returned by the Advanced Billing API.
/// </summary>
public class MaxioSubscription
{
    public long Id { get; set; }

    /// <summary>
    /// Current state, e.g. active, trialing, past_due, canceled, expired.
    /// </summary>
    public string? State { get; set; }

    public long? ProductPriceInCents { get; set; }
    public long? BalanceInCents { get; set; }
    public string? PaymentCollectionMethod { get; set; }
    public string? Currency { get; set; }

    /// <summary>
    /// End of the current recurring period — when the next regularly scheduled charge attempt occurs
    /// (Maxio's read-model equivalent of the subscription's next billing date).
    /// </summary>
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }

    /// <summary>
    /// When payment capture will be tried or retried. Tracks <see cref="CurrentPeriodEndsAt"/> unless a
    /// renewal payment failed and must be retried.
    /// </summary>
    public DateTimeOffset? NextAssessmentAt { get; set; }

    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public bool? CancelAtEndOfPeriod { get; set; }

    public MaxioCustomer? Customer { get; set; }
    public MaxioProduct? Product { get; set; }
}

/// <summary>
/// Payload for creating a Maxio customer (POST /customers.json).
/// </summary>
public class NewMaxioCustomer
{
    public string Email { get; set; } = string.Empty;
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;

    /// <summary>
    /// Unique application-side identifier. Maxio rejects a second customer with the same reference (422).
    /// </summary>
    public string Reference { get; set; } = string.Empty;

    public string? Organization { get; set; }
}

/// <summary>
/// Payload for creating a Maxio subscription (POST /subscriptions.json).
/// </summary>
public class NewMaxioSubscription
{
    /// <summary>Plan to subscribe to — specify either <see cref="ProductHandle"/> or <see cref="ProductId"/>.</summary>
    public string? ProductHandle { get; set; }

    public long? ProductId { get; set; }

    /// <summary>Existing customer — specify either <see cref="CustomerId"/> or <see cref="CustomerReference"/>.</summary>
    public long? CustomerId { get; set; }

    public string? CustomerReference { get; set; }

    /// <summary>
    /// Defaults to "remittance" (invoice-based collection), which allows subscribing without a payment
    /// profile on file. Set to null to let the site/product default apply.
    /// </summary>
    public string? PaymentCollectionMethod { get; set; } = "remittance";

    /// <summary>
    /// Optional duplicate-prevention token sent at the top level of the request body. A repeated request
    /// with the same token is rejected with 409 instead of creating a second subscription.
    /// </summary>
    public string? UniquenessToken { get; set; }
}
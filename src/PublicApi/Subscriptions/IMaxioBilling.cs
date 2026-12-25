using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public interface IMaxioBilling
{
    Task<PlanPage> ListPlansAsync(int page, CancellationToken cancellationToken);
    Task<BillingSite> GetSiteAsync(CancellationToken cancellationToken);
    Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken);
    Task<BillingCustomer> CreateCustomerAsync(string firstName, string lastName, string email, string reference, CancellationToken cancellationToken);
    Task<BillingSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken);
    Task<BillingSubscription> CreateSubscriptionAsync(int customerId, string productHandle, string reference, bool relationshipInvoicing, CancellationToken cancellationToken);
    Task<SubscriptionPage> ListSubscriptionsAsync(int customerId, int page, CancellationToken cancellationToken);
}

public sealed record BillingPlan(string Handle, string? Name, long? PriceInCents, int? Interval, string? IntervalUnit);
public sealed record BillingCustomer(int Id, string Reference);
public sealed record BillingSite(bool? RelationshipInvoicingEnabled, bool? Test);
public sealed record BillingSubscription(int Id, string? Reference, int? CustomerId, string? ProductHandle, string? ProductName, long? PriceInCents, string? Currency, string? State, DateTimeOffset? NextBillingDate, long? BalanceInCents = null, string? PaymentCollectionMethod = null);
public sealed record PlanPage(IReadOnlyList<BillingPlan> Items, bool HasMore);
public sealed record SubscriptionPage(IReadOnlyList<BillingSubscription> Items, bool HasMore);

// The inner exception is retained for diagnostics and may contain sensitive provider data.
// Never serialize or log it without a separate sanitization policy.
public sealed class BillingProviderException : Exception
{
    public int? StatusCode { get; }
    public bool OutcomeUnknown { get; }

    public BillingProviderException(int? statusCode, bool outcomeUnknown, Exception? cause = null)
        : base("The billing provider request could not be completed.", cause)
    {
        StatusCode = statusCode;
        OutcomeUnknown = outcomeUnknown;
    }
}

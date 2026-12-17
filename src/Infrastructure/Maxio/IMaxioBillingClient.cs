using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public interface IMaxioBillingClient
{
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default);

    Task<MaxioCustomerInfo?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    Task<MaxioCustomerInfo> CreateCustomerAsync(BillingCustomer customer, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SubscriptionInfo>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    Task<SubscriptionInfo?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    Task<SubscriptionInfo> CreateSubscriptionAsync(long customerId, string productHandle, string reference, CancellationToken cancellationToken = default);
}

public sealed record MaxioCustomerInfo(
    long Id,
    string? Reference,
    string? Email,
    string? FirstName,
    string? LastName);

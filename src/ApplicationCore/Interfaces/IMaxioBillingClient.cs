using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Models;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IMaxioBillingClient
{
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(string productFamilyHandle, CancellationToken cancellationToken = default);
    Task<MaxioCustomer?> LookupCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);
    Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerRequest request, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SubscriptionDetails>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default);
    Task<SubscriptionDetails> CreateSubscriptionAsync(MaxioSubscriptionRequest request, CancellationToken cancellationToken = default);
}

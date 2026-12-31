using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Access to the external billing system. References are unique keys assigned by this application, which
/// the billing system enforces: creating a second record with the same reference is rejected.
/// </summary>
/// <exception cref="BillingRejectedException">The billing system refused the request.</exception>
/// <exception cref="BillingUnavailableException">
/// The billing system could not be used. After a create, the outcome is unknown.
/// </exception>
public interface IBillingGateway
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync();
    Task<long?> FindCustomerIdAsync(string reference);
    Task<long> CreateCustomerAsync(string reference, string email);
    Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(long customerId);
    Task<Subscription?> FindSubscriptionAsync(string reference);
    Task<Subscription> CreateSubscriptionAsync(string reference, long customerId, SubscriptionPlan plan);
}

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class PlanUnavailableException : Exception;
public sealed class IncompleteCatalogException : Exception;

public sealed class SubscriptionService(MaxioBilling billing, BillingWrites writes)
{
    private static string CustomerReference(ApplicationUser user) => "eshop-" + user.Id;

    public Task<PlansResponse> PlansAsync(CancellationToken ct) => billing.ListPlansAsync(ct);

    public async Task<MySubscriptionsResponse> MineAsync(ApplicationUser user, CancellationToken ct)
    {
        var customer = await billing.FindCustomerAsync(CustomerReference(user), ct);
        return new MySubscriptionsResponse
        {
            Subscriptions = customer == null ? [] : await billing.ListSubscriptionsAsync(customer.Id, ct)
        };
    }

    public async Task<SubscribeResponse> SubscribeAsync(ApplicationUser user, SubscribeRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle))
            throw new PlanUnavailableException();

        var catalog = await PlansAsync(ct);
        var plan = catalog.Plans.FirstOrDefault(p => p.Handle == request.ProductHandle);
        if (plan == null)
        {
            if (catalog.IsTruncated)
                throw new IncompleteCatalogException();
            throw new PlanUnavailableException();
        }

        var reference = CustomerReference(user);
        var customer = await writes.EnsureAsync(reference, null,
            () => billing.FindCustomerAsync(reference, ct),
            _ => billing.CreateCustomerAsync(reference, user.Email!, ct),
            c => c.Id, ct);

        var subscription = await writes.EnsureAsync(reference, plan.Handle,
            () => billing.FindEnrollmentAsync(customer.Id, plan.Handle, ct),
            key => billing.CreateSubscriptionAsync(customer.Id, plan.Handle, key, ct),
            s => s.Id, ct);

        return new SubscribeResponse(request.CorrelationId()) { Subscription = subscription };
    }
}

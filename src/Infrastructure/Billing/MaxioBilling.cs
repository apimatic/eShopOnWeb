using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioBilling(MaxioClient client, IOptions<MaxioOptions> options, EnrollmentLock enrollmentLock)
    : ISubscriptionBilling
{
    private readonly string _family = options.Value.ProductFamilyHandle!;

    public async Task<IReadOnlyList<SubscriptionPlan>> PlansAsync(CancellationToken cancellationToken)
    {
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; ; page++)
        {
            var products = await client.ProductsAsync(_family, page, cancellationToken);
            foreach (var item in products)
            {
                var product = item?.Product ?? throw new BillingException(BillingFailure.InvalidResponse);
                if (product.ArchivedAt != null || product.RequireCreditCard || string.IsNullOrWhiteSpace(product.Handle) ||
                    product.ProductFamily?.ArchivedAt != null || !InFamily(product)) continue;

                plans.Add(ToPlan(product));
            }
            if (products.Length < MaxioClient.PageSize) return plans;
        }
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken)
    {
        // The family endpoint, not an arbitrary request handle, authorizes the purchase.
        var plans = await PlansAsync(cancellationToken);
        if (!plans.Any(plan => plan.Handle == productHandle)) throw new BillingException(BillingFailure.UnknownPlan);

        var reference = CustomerReference(userId);
        return await enrollmentLock.RunAsync(reference, async () =>
        {
            var customer = await client.FindCustomerAsync(reference, cancellationToken);
            if (customer == null)
            {
                try
                {
                    customer = await client.CreateCustomerAsync(reference, email);
                }
                catch (BillingException ex) when (ex.Failure == BillingFailure.Rejected)
                {
                    // Another writer may have won the unique customer reference.
                    customer = await client.FindCustomerAsync(reference, cancellationToken);
                    if (customer == null) throw;
                }
            }

            var existing = await FindEnrollmentAsync(customer, productHandle, cancellationToken);
            if (existing != null) return new Enrollment(existing, false);

            var key = SHA256.HashData(Encoding.UTF8.GetBytes($"{reference}:{productHandle}"));
            var subscriptionReference = $"eshop-{Convert.ToHexString(key)}";
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var response = await client.CreateSubscriptionAsync(customer.Id, productHandle, subscriptionReference);
                var created = VerifySubscription(response, customer);
                if (created.Product?.Handle != productHandle || !InFamily(created.Product) ||
                    (created.Reference != null && created.Reference != subscriptionReference))
                    throw new BillingException(BillingFailure.InvalidResponse);

                return new Enrollment(ToSubscription(created), true);
            }
            catch (BillingException)
            {
                // A conflict or lost response can still mean the subscription exists.
                // Reconcile by reading Maxio; never resubmit a possibly committed POST.
                existing = await FindEnrollmentAsync(customer, productHandle, cancellationToken);
                if (existing == null) throw;
                return new Enrollment(existing, false);
            }
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<Subscription>> SubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await client.FindCustomerAsync(CustomerReference(userId), cancellationToken);
        return customer == null ? Array.Empty<Subscription>() : await ListAsync(customer, cancellationToken);
    }

    private async Task<Subscription?> FindEnrollmentAsync(Customer customer, string handle, CancellationToken ct) =>
        (await ListAsync(customer, ct)).FirstOrDefault(s => s.Plan.Handle == handle);

    private async Task<IReadOnlyList<Subscription>> ListAsync(Customer customer, CancellationToken ct)
    {
        var items = await client.SubscriptionsAsync(customer.Id, ct);
        return items.Select(item => VerifySubscription(item, customer))
            .Where(s => s.Product?.Handle != null && InFamily(s.Product))
            .Select(ToSubscription).ToList();
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private bool InFamily(Product product) => product.ProductFamily?.Handle is not string handle || handle == _family;

    private static MaxioSubscription VerifySubscription(SubscriptionResponse? response, Customer customer)
    {
        if (response?.Subscription is not { Id: > 0 } subscription ||
            subscription.Customer?.Id != customer.Id ||
            (subscription.Customer.Reference != null && subscription.Customer.Reference != customer.Reference))
            throw new BillingException(BillingFailure.InvalidResponse);
        return subscription;
    }

    private static SubscriptionPlan ToPlan(Product product)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            product.PriceInCents == null || product.Interval is not > 0 || string.IsNullOrWhiteSpace(product.IntervalUnit))
            throw new BillingException(BillingFailure.InvalidResponse);

        return new SubscriptionPlan(product.Handle, product.Name, product.PriceInCents.Value,
            product.Interval.Value, product.IntervalUnit);
    }

    private static Subscription ToSubscription(MaxioSubscription subscription)
    {
        if (subscription.Product == null || string.IsNullOrWhiteSpace(subscription.Currency) || string.IsNullOrWhiteSpace(subscription.State))
            throw new BillingException(BillingFailure.InvalidResponse);

        return new Subscription(subscription.Id, ToPlan(subscription.Product), subscription.Currency,
            subscription.State, subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt);
    }
}

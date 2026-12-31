using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioBilling(MaxioClient client) : ISubscriptionBilling
{
    // Bound local contention and memory. Maxio's unique references also guard across processes.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var site = await client.ReadSiteAsync(cancellationToken);
        return await GetPlansAsync(site.Currency, cancellationToken);
    }

    private async Task<List<SubscriptionPlan>> GetPlansAsync(string currency, CancellationToken token)
    {
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; ; page++)
        {
            var products = await client.ListProductsAsync(page, token);
            foreach (var item in products)
            {
                var product = item?.Product ?? throw new BillingException(BillingFailure.InvalidResponse);
                if (product.ProductFamily?.Handle == client.FamilyHandle && product.ArchivedAt == null &&
                    !product.RequireCreditCard && !string.IsNullOrWhiteSpace(product.Handle))
                {
                    plans.Add(ToPlan(product, product.PriceInCents, currency));
                }
            }
            if (products.Length < MaxioClient.PageSize)
            {
                return plans;
            }
        }
    }

    public async Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle,
        CancellationToken cancellationToken)
    {
        var site = await client.ReadSiteAsync(cancellationToken);
        var plans = await GetPlansAsync(site.Currency, cancellationToken);
        if (!plans.Any(p => p.ProductHandle == productHandle))
        {
            throw new BillingException(BillingFailure.UnknownPlan);
        }

        var gate = Gates[(uint)userId.GetHashCode() % Gates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var customer = await EnsureCustomerAsync(CustomerReference(userId), email, cancellationToken);
            var existing = await FindEnrollmentAsync(customer, productHandle, cancellationToken);
            if (existing != null)
            {
                return new Enrollment(existing, false);
            }

            var reference = $"{customer.Reference}-{productHandle}";
            try
            {
                var response = await client.CreateSubscriptionAsync(customer.Id, productHandle, reference, site, cancellationToken);
                var subscription = ToSubscription(response, customer);
                if (subscription?.Plan.ProductHandle != productHandle || response.Subscription.Reference != reference)
                {
                    throw new BillingException(BillingFailure.InvalidResponse);
                }
                return new Enrollment(subscription, true);
            }
            catch (BillingException ex) when (ex.Failure == BillingFailure.Rejected)
            {
                // Another instance may have won the reference. Confirm ownership and plan before replaying.
                existing = await FindEnrollmentAsync(customer, productHandle, cancellationToken);
                if (existing == null)
                {
                    throw;
                }
                return new Enrollment(existing, false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<MaxioClient.Customer> EnsureCustomerAsync(string reference, string email, CancellationToken token)
    {
        var customer = await client.FindCustomerAsync(reference, token);
        if (customer != null)
        {
            return customer;
        }
        try
        {
            return await client.CreateCustomerAsync(reference, email, token);
        }
        catch (BillingException ex) when (ex.Failure == BillingFailure.Rejected)
        {
            customer = await client.FindCustomerAsync(reference, token);
            if (customer == null)
            {
                throw;
            }
            return customer;
        }
    }

    private async Task<Subscription?> FindEnrollmentAsync(MaxioClient.Customer customer, string handle, CancellationToken token) =>
        (await GetSubscriptionsAsync(customer, token)).FirstOrDefault(s => s.Plan.ProductHandle == handle);

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await client.FindCustomerAsync(CustomerReference(userId), cancellationToken);
        return customer == null ? [] : await GetSubscriptionsAsync(customer, cancellationToken);
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private async Task<List<Subscription>> GetSubscriptionsAsync(MaxioClient.Customer customer, CancellationToken token)
    {
        var responses = await client.ListSubscriptionsAsync(customer.Id, token);
        return responses.Select(r => ToSubscription(r, customer)).OfType<Subscription>().ToList();
    }

    private Subscription? ToSubscription(MaxioClient.SubscriptionResponse response, MaxioClient.Customer customer)
    {
        var value = response?.Subscription;
        if (value?.Customer?.Id != customer.Id || value.Customer.Reference != customer.Reference ||
            value.Id <= 0 || string.IsNullOrWhiteSpace(value.State))
        {
            throw new BillingException(BillingFailure.InvalidResponse);
        }
        if (value.Product?.ProductFamily?.Handle != client.FamilyHandle)
        {
            return null;
        }

        var plan = ToPlan(value.Product, value.ProductPriceInCents, value.Currency);
        return new Subscription(value.Id, plan, value.State, value.NextAssessmentAt);
    }

    private static SubscriptionPlan ToPlan(MaxioClient.Product product, long? price, string currency)
    {
        if (price == null || product.Interval <= 0 || string.IsNullOrWhiteSpace(product.IntervalUnit) ||
            string.IsNullOrWhiteSpace(product.Name) || string.IsNullOrWhiteSpace(product.Handle) ||
            string.IsNullOrWhiteSpace(currency))
        {
            throw new BillingException(BillingFailure.InvalidResponse);
        }
        return new SubscriptionPlan(product.Handle, product.Name, price.Value, currency, product.Interval, product.IntervalUnit);
    }
}

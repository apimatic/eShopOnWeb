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

public sealed class MaxioSubscriptionBilling(MaxioClient client, IOptions<MaxioOptions> options,
    MaxioConcurrency concurrency) : ISubscriptionBilling
{
    private readonly string _family = options.Value.ProductFamilyHandle!;

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        const int pageSize = 200;
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; ; page++)
        {
            var products = await client.SendAsync<ProductResponse[]>(
                $"products.json?page={page}&per_page={pageSize}", cancellationToken);
            foreach (var item in products)
            {
                var product = item?.Product ?? throw InvalidResponse();
                if (product.ProductFamily?.Handle == _family && product.ProductFamily.ArchivedAt == null &&
                    product.ArchivedAt == null && !product.RequireCreditCard && !string.IsNullOrWhiteSpace(product.Handle))
                    plans.Add(product.ToPlan());
            }

            if (products.Length < pageSize)
                return plans;
        }
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(userId, cancellationToken);
        return customer == null ? Array.Empty<Subscription>() : await ReadSubscriptionsAsync(customer, cancellationToken);
    }

    public async Task<Enrollment?> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken)
    {
        var gate = concurrency.ForUser(userId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var plans = await ListPlansAsync(cancellationToken);
            if (!plans.Any(p => p.ProductHandle == productHandle))
                return null;

            var customer = await FindCustomerAsync(userId, cancellationToken)
                ?? await CreateCustomerAsync(userId, email, cancellationToken);
            var existing = await FindEnrollmentAsync(customer, productHandle, cancellationToken);
            if (existing != null)
                return new Enrollment(existing, false);

            // Stable across retries and replicas. Maxio's token window is only 60 minutes;
            // the customer-scoped read above makes longer-lived replays safe too.
            var token = Token($"subscription:{userId}:{productHandle}");
            try
            {
                var result = await client.SendAsync<SubscriptionResponse>("subscriptions.json", cancellationToken, new
                {
                    subscription = new
                    {
                        customer_id = customer.Id,
                        product_handle = productHandle,
                        reference = token,
                        payment_collection_method = "remittance"
                    },
                    uniqueness_token = token
                });
                var subscription = ToSubscription(result, customer);
                if (subscription == null || subscription.Plan.ProductHandle != productHandle)
                    throw InvalidResponse();
                return new Enrollment(subscription, true);
            }
            catch (BillingException ex) when (ex.Failure != BillingFailure.Unavailable)
            {
                // A conflict, lost response or timeout doesn't tell us if the write took effect.
                var recovered = await FindEnrollmentAsync(customer, productHandle, cancellationToken);
                if (recovered == null) throw;
                return new Enrollment(recovered, false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Customer?> FindCustomerAsync(string userId, CancellationToken cancellationToken)
    {
        var result = await client.FindAsync<CustomerResponse>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(userId)}", cancellationToken);
        return result == null ? null : CheckCustomer(result, userId);
    }

    private async Task<Customer> CreateCustomerAsync(string userId, string email, CancellationToken cancellationToken)
    {
        try
        {
            // Identity stores no given/family name. Don't infer personal names from the email address.
            var result = await client.SendAsync<CustomerResponse>("customers.json", cancellationToken, new
            {
                customer = new { reference = userId, email, first_name = "eShop", last_name = "Shopper" },
                uniqueness_token = Token($"customer:{userId}")
            });
            return CheckCustomer(result, userId);
        }
        catch (BillingException ex) when (ex.Failure != BillingFailure.Unavailable)
        {
            var recovered = await FindCustomerAsync(userId, cancellationToken);
            if (recovered == null) throw;
            return recovered;
        }
    }

    private static Customer CheckCustomer(CustomerResponse response, string userId) =>
        response.Customer is { Id: > 0 } customer && customer.Reference == userId ? customer : throw InvalidResponse();

    private async Task<Subscription?> FindEnrollmentAsync(Customer customer, string handle, CancellationToken cancellationToken) =>
        (await ReadSubscriptionsAsync(customer, cancellationToken)).FirstOrDefault(s => s.Plan.ProductHandle == handle &&
            s.State is not ("canceled" or "expired" or "failed_to_create"));

    private async Task<IReadOnlyList<Subscription>> ReadSubscriptionsAsync(Customer customer, CancellationToken cancellationToken)
    {
        var result = await client.SendAsync<SubscriptionResponse[]>(
            $"customers/{customer.Id}/subscriptions.json", cancellationToken);
        return result.Select(item => ToSubscription(item, customer)).OfType<Subscription>().ToList();
    }

    private Subscription? ToSubscription(SubscriptionResponse result, Customer customer)
    {
        var sub = result?.Subscription ?? throw InvalidResponse();
        if (sub.Customer != customer || sub.Id <= 0 || string.IsNullOrWhiteSpace(sub.State))
            throw InvalidResponse();
        if (sub.Product?.ProductFamily?.Handle != _family)
            return null; // Includes component-only subscriptions.

        return new Subscription(sub.Id, sub.Product.ToPlan(), sub.State, sub.Currency,
            sub.CurrentPeriodEndsAt ?? sub.NextAssessmentAt);
    }

    private static string Token(string value) =>
        new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 16)).ToString();

    private static BillingException InvalidResponse() => new(BillingFailure.InvalidResponse);

    private record CustomerResponse(Customer Customer);
    private record Customer(long Id, string Reference);
    private record ProductResponse(Product Product);
    private record Family(string Handle, DateTimeOffset? ArchivedAt);
    private record Product(string Handle, string Name, long? PriceInCents, int Interval, string IntervalUnit,
        DateTimeOffset? ArchivedAt, bool RequireCreditCard, Family ProductFamily)
    {
        public SubscriptionPlan ToPlan() => PriceInCents.HasValue && Interval > 0 && !string.IsNullOrWhiteSpace(Handle)
            && !string.IsNullOrWhiteSpace(Name) && !string.IsNullOrWhiteSpace(IntervalUnit)
            ? new(Handle, Name, PriceInCents.Value, Interval, IntervalUnit) : throw InvalidResponse();
    }

    private record SubscriptionResponse(MaxioSubscription Subscription);
    private record MaxioSubscription(long Id, Customer Customer, Product? Product, string State, string? Currency,
        DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextAssessmentAt);
}

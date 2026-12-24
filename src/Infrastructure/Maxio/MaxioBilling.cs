using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioBilling(MaxioClient client) : ISubscriptionBilling
{
    // Bound local contention without retaining one lock per account. Maxio's unique
    // references, not these locks, protect across processes and lost responses.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await ListProductsAsync(cancellationToken);
        var site = await client.GetAsync<SiteResponse>("site.json", cancellationToken);
        var currency = site.Site?.Currency ?? throw new JsonException();
        return products.Select(p => p.ToPlan(currency)).ToList();
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken)
    {
        var customer = await LookupAsync(CustomerReference(userId), cancellationToken);
        if (customer == null)
        {
            return Array.Empty<Subscription>();
        }

        var subscriptions = await ListAsync(customer, cancellationToken);
        return subscriptions.Select(s => s.ToSubscription()).ToList();
    }

    public async Task<Enrollment?> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken)
    {
        var products = await ListProductsAsync(cancellationToken);
        if (!products.Any(p => p.Handle == productHandle))
        {
            return null;
        }

        var gate = Gates[(uint)userId.GetHashCode() % Gates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            var customer = await EnsureCustomerAsync(CustomerReference(userId), email, cancellationToken);
            var reference = SubscriptionReference(customer.Reference, productHandle);
            var existing = await FindEnrollmentAsync(customer, reference, cancellationToken);
            if (existing != null)
            {
                return new Enrollment(existing.ToSubscription(), false);
            }

            var body = new
            {
                subscription = new
                {
                    customerId = customer.Id,
                    productHandle,
                    reference,
                    paymentCollectionMethod = "remittance"
                }
            };
            try
            {
                var result = await client.PostAsync<SubscriptionResponse>("subscriptions.json", body, cancellationToken);
                var subscription = result.Subscription;
                if (subscription?.Customer != customer || subscription.Reference != reference
                    || subscription.Product?.Handle != productHandle || subscription.Product.ProductFamily?.Handle != client.FamilyHandle)
                {
                    throw new JsonException();
                }

                return new Enrollment(subscription.ToSubscription(), true);
            }
            catch (HttpRequestException ex) when (IsPossibleDuplicate(ex))
            {
                var winner = await FindEnrollmentAsync(customer, reference, cancellationToken);
                if (winner == null) throw;
                return new Enrollment(winner.ToSubscription(), false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<List<Product>> ListProductsAsync(CancellationToken token)
    {
        const int pageSize = 200;
        var family = Uri.EscapeDataString(client.FamilyHandle);
        var products = new List<Product>();
        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{family}/products.json?page={page}&per_page={pageSize}&include_archived=false";
            var rows = await client.GetAsync<ProductResponse[]>(path, token);
            foreach (var row in rows)
            {
                var product = row?.Product ?? throw new JsonException();
                if (product.ProductFamily?.Handle == client.FamilyHandle && product.ProductFamily.ArchivedAt == null
                    && product.ArchivedAt == null && !string.IsNullOrWhiteSpace(product.Handle))
                {
                    products.Add(product);
                }
            }

            if (rows.Length < pageSize) return products;
        }
    }

    private async Task<Customer?> LookupAsync(string reference, CancellationToken token)
    {
        try
        {
            var result = await client.GetAsync<CustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", token);
            return ValidateCustomer(result.Customer, reference);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer> EnsureCustomerAsync(string reference, string email, CancellationToken token)
    {
        var existing = await LookupAsync(reference, token);
        if (existing != null) return existing;

        // Identity stores email but no personal names. Use an account label for the required name fields.
        var body = new { customer = new { reference, email, firstName = "eShop", lastName = "Shopper" } };
        try
        {
            var result = await client.PostAsync<CustomerResponse>("customers.json", body, token);
            return ValidateCustomer(result.Customer, reference);
        }
        catch (HttpRequestException ex) when (IsPossibleDuplicate(ex))
        {
            var winner = await LookupAsync(reference, token);
            if (winner == null) throw;
            return winner;
        }
    }

    private static Customer ValidateCustomer(Customer customer, string reference) =>
        customer?.Reference == reference && customer.Id > 0 ? customer : throw new JsonException();

    private async Task<MaxioSubscription[]> ListAsync(Customer customer, CancellationToken token)
    {
        var rows = await client.GetAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", token);
        return rows.Select(row => row?.Subscription?.Customer == customer ? row.Subscription : throw new JsonException())
            .Where(s => s.Product?.ProductFamily?.Handle == client.FamilyHandle).ToArray();
    }

    private async Task<MaxioSubscription?> FindEnrollmentAsync(Customer customer, string reference, CancellationToken token) =>
        (await ListAsync(customer, token)).FirstOrDefault(s => s.Reference == reference);

    private static bool IsPossibleDuplicate(HttpRequestException ex) =>
        ex.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict;

    private static string CustomerReference(string userId) => $"eshop-{userId}";

    private static string SubscriptionReference(string customerReference, string handle)
    {
        var key = Encoding.UTF8.GetBytes($"{customerReference}\n{handle}");
        return $"eshop-{Convert.ToHexString(SHA256.HashData(key))}";
    }
}

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// Wire models are projections of maxio-spec/maxio/components/schemas. Never expose
// Maxio's customer, payment or error objects in the shopper-facing API.
internal sealed class MaxioClient(HttpClient http, string familyHandle, ILogger logger)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private const int PageSize = 200;

    internal record Customer(long Id, string Reference);
    private record Family(string Handle, DateTimeOffset? ArchivedAt);
    private record Product(string? Handle, string Name, long? PriceInCents, int Interval, string IntervalUnit,
        DateTimeOffset? ArchivedAt, bool RequireCreditCard, Family? ProductFamily)
    {
        public SubscriptionPlan ToPlan()
        {
            if (string.IsNullOrWhiteSpace(Handle) || string.IsNullOrWhiteSpace(Name) || PriceInCents == null ||
                Interval <= 0 || string.IsNullOrWhiteSpace(IntervalUnit))
                throw new BillingException(BillingFailure.InvalidResponse);

            return new(Handle, Name, PriceInCents.Value, Interval, IntervalUnit);
        }
    }

    private record MaxioSubscription(long Id, Customer? Customer, Product? Product, string Currency,
        string State, DateTimeOffset? NextAssessmentAt)
    {
        public Subscription ToSubscription(Customer expectedCustomer)
        {
            if (Id <= 0 || Customer != expectedCustomer || Product == null ||
                string.IsNullOrWhiteSpace(Currency) || string.IsNullOrWhiteSpace(State))
                throw new BillingException(BillingFailure.InvalidResponse);

            return new(Id, Product.ToPlan(), Currency, State, NextAssessmentAt);
        }
    }

    private record ProductResponse(Product Product);
    private record CustomerResponse(Customer Customer);
    private record SubscriptionResponse(MaxioSubscription Subscription);
    private record ErrorResponse(JsonElement Errors);

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken ct)
    {
        var plans = new List<SubscriptionPlan>();
        var path = $"product_families/handle:{Uri.EscapeDataString(familyHandle)}/products.json";
        for (var page = 1; ; page++)
        {
            var products = await SendAsync<ProductResponse[]>($"{path}?include_archived=false&page={page}&per_page={PageSize}", ct);
            foreach (var item in products!)
            {
                var product = item?.Product ?? throw new BillingException(BillingFailure.InvalidResponse);
                if (product.ArchivedAt == null && !product.RequireCreditCard && !string.IsNullOrWhiteSpace(product.Handle) &&
                    product.ProductFamily?.Handle == familyHandle && product.ProductFamily.ArchivedAt == null)
                    plans.Add(product.ToPlan());
            }
            if (products.Length < PageSize) return plans;
        }
    }

    public async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var result = await SendAsync<CustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", ct, allowMissing: true);
        return result == null ? null : VerifyCustomer(result.Customer, reference);
    }

    public async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        // Identity has no given/family names; Maxio requires both on creation.
        var body = new { customer = new { first_name = "eShop", last_name = "Shopper", email, reference } };
        var response = await SendAsync<CustomerResponse>("customers.json", ct, body);
        return VerifyCustomer(response!.Customer, reference);
    }

    private static Customer VerifyCustomer(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference ? customer : throw new BillingException(BillingFailure.InvalidResponse);

    public async Task<IReadOnlyList<Subscription>> GetSubscriptionsAsync(Customer customer, CancellationToken ct)
    {
        var items = await SendAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", ct);
        var subscriptions = new List<Subscription>();
        foreach (var item in items!)
        {
            var subscription = item?.Subscription ?? throw new BillingException(BillingFailure.InvalidResponse);
            // Component-only subscriptions have a null product and are not plan enrollments.
            if (subscription.Product?.ProductFamily?.Handle == familyHandle && subscription.Product.Handle != null)
                subscriptions.Add(subscription.ToSubscription(customer));
        }
        return subscriptions;
    }

    public async Task<Subscription> CreateSubscriptionAsync(Customer customer, string handle, string reference, CancellationToken ct)
    {
        // Relationship Invoicing: issue an invoice rather than attempting to charge a card.
        var body = new
        {
            subscription = new { customer_id = customer.Id, product_handle = handle, reference, payment_collection_method = "remittance" }
        };
        var result = await SendAsync<SubscriptionResponse>("subscriptions.json", ct, body);
        var subscription = result!.Subscription;
        if (subscription?.Product?.Handle != handle || subscription.Product.ProductFamily?.Handle != familyHandle)
            throw new BillingException(BillingFailure.InvalidResponse);

        return subscription.ToSubscription(customer);
    }

    private async Task<T?> SendAsync<T>(string path, CancellationToken ct, object? body = null, bool allowMissing = false) where T : class
    {
        // Preserve any path prefix on a BaseUrl override, with or without its final slash.
        var url = $"{http.BaseAddress!.AbsoluteUri.TrimEnd('/')}/{path}";
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
        if (body != null) request.Content = JsonContent.Create(body, options: Json);
        try
        {
            using var response = await http.SendAsync(request, ct);
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
                logger.LogWarning("Maxio {Operation} returned HTTP {StatusCode}", typeof(T).Name, (int)response.StatusCode);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                throw new BillingException(BillingFailure.NotProcessed);
            if (response.StatusCode == HttpStatusCode.UnprocessableEntity && body != null)
            {
                // Error-List-Response and Customer-Error-Response (array or customer object).
                var error = await response.Content.ReadFromJsonAsync<ErrorResponse>(Json, ct);
                if (error?.Errors.ValueKind == JsonValueKind.Array ||
                    (path == "customers.json" && error?.Errors.ValueKind == JsonValueKind.Object))
                    throw new BillingException(BillingFailure.Rejected);
            }
            if (!response.IsSuccessStatusCode)
                throw new BillingException(BillingFailure.Unavailable);

            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new BillingException(BillingFailure.InvalidResponse);
        }
        catch (JsonException) { throw new BillingException(BillingFailure.InvalidResponse); }
        catch (HttpRequestException) { throw new BillingException(BillingFailure.Unavailable); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new BillingException(BillingFailure.Unavailable); }
    }
}

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioException : Exception
{
    public HttpStatusCode? StatusCode { get; }
    public MaxioException(HttpStatusCode? statusCode) : base("The billing service could not complete the request.") => StatusCode = statusCode;
}

public sealed class MaxioClient
{
    private readonly HttpClient _http;
    private readonly MaxioSettings _settings;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    public MaxioClient(HttpClient http, IOptions<MaxioSettings> settings) { _http = http; _settings = settings.Value; }
    private static string Escape(string value) => Uri.EscapeDataString(value);

    private async Task<T?> Send<T>(HttpMethod method, string path, object? body, bool allowNotFound, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, _http.BaseAddress!.AbsoluteUri.TrimEnd('/') + "/" + path);
        if (body != null) request.Content = JsonContent.Create(body);
        using var response = await _http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound && allowNotFound) return default;
        if (!response.IsSuccessStatusCode) throw new MaxioException(response.StatusCode);
        try { return await response.Content.ReadFromJsonAsync<T>(JsonOptions, ct) ?? throw new MaxioException(response.StatusCode); }
        catch (JsonException) { throw new MaxioException(response.StatusCode); }
    }

    public async Task<List<SubscriptionPlan>> Plans(CancellationToken ct)
    {
        var site = await Send<SiteEnvelope>(HttpMethod.Get, "site.json", null, false, ct) ?? throw new MaxioException(null);
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; ; page++)
        {
            var products = await Send<List<ProductEnvelope>>(HttpMethod.Get, $"product_families/handle:{Escape(_settings.ProductFamilyHandle)}/products.json?per_page=200&page={page}", null, false, ct) ?? throw new MaxioException(null);
            foreach (var item in products)
                if (item.Product.ArchivedAt == null && !string.IsNullOrWhiteSpace(item.Product.Handle))
                    plans.Add(new(item.Product.Handle, item.Product.Name, item.Product.Description, item.Product.PriceInCents, site.Site.Currency, item.Product.Interval, item.Product.IntervalUnit, item.Product.RequireCreditCard, site.Site.RelationshipInvoicingEnabled ? "remittance" : "invoice"));
            if (products.Count < 200) return plans;
        }
    }
    public async Task<MaxioCustomer?> FindCustomer(string reference, CancellationToken ct) =>
        (await Send<CustomerEnvelope>(HttpMethod.Get, $"customers/lookup.json?reference={Escape(reference)}", null, true, ct))?.Customer;

    public async Task<MaxioCustomer> EnsureCustomer(string reference, string email, CancellationToken ct)
    {
        var found = await FindCustomer(reference, ct);
        if (found != null) return found;
        try
        {
            var body = new { customer = new { first_name = email, last_name = "Customer", email, reference } };
            return (await Send<CustomerEnvelope>(HttpMethod.Post, "customers.json", body, false, ct))!.Customer;
        }
        catch (MaxioException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // The contract enforces unique customer references; another request may have created it.
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var existing = await FindCustomer(reference, ct);
                if (existing != null) return existing;
                if (attempt < 2) await Task.Delay(250, ct);
            }
            throw;
        }
    }
    public async Task<MaxioSubscription?> FindSubscription(string reference, CancellationToken ct) =>
        (await Send<SubscriptionEnvelope>(HttpMethod.Get, $"subscriptions/lookup.json?reference={Escape(reference)}", null, true, ct))?.Subscription;
    public async Task<MaxioSubscription> CreateSubscription(string handle, long customerId, string reference, string collectionMethod, CancellationToken ct)
    {
        var body = new { subscription = new { product_handle = handle, customer_id = customerId, reference, payment_collection_method = collectionMethod } };
        return (await Send<SubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", body, false, ct))!.Subscription;
    }
    public async Task<List<MaxioSubscription>> Subscriptions(long customerId, CancellationToken ct)
    {
        var result = new List<MaxioSubscription>();
        for (var page = 1; ; page++)
        {
            var batch = await Send<List<SubscriptionEnvelope>>(HttpMethod.Get, $"subscriptions.json?customer_id={customerId}&per_page=200&page={page}", null, false, ct) ?? throw new MaxioException(null);
            foreach (var item in batch) result.Add(item.Subscription);
            if (batch.Count < 200) return result;
        }
    }
}

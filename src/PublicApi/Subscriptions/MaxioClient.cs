using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioClient(HttpClient http, IOptions<MaxioOptions> options,
    IHostEnvironment environment, ILogger<MaxioClient> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public async Task<MaxioSite> ReadSiteAsync(CancellationToken ct)
    {
        var result = await SendAsync<SiteEnvelope>("readSite", HttpMethod.Get, "site.json", HttpStatusCode.OK, ct);
        var site = result?.Site;
        if (site is null || site.Id <= 0 || string.IsNullOrWhiteSpace(site.Currency))
            throw BillingException.InvalidResponse();
        if (environment.IsDevelopment() && site.Test != true)
        {
            logger.LogWarning("Maxio site did not identify itself as a test site; refusing to use it in Development.");
            throw BillingException.Unavailable();
        }
        return site;
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken ct)
    {
        var products = await ListPagesAsync<ProductEnvelope>("listProducts", "products.json?include_archived=false", ct);
        var available = new List<MaxioProduct>();
        foreach (var entry in products)
        {
            var product = entry?.Product ?? throw BillingException.InvalidResponse();
            if (product.ArchivedAt is null && product.ProductFamily?.Handle == options.Value.ProductFamilyHandle
                && !string.IsNullOrWhiteSpace(product.Handle))
            {
                if (string.IsNullOrWhiteSpace(product.Name) || product.PriceInCents is null || product.Interval is null
                    || string.IsNullOrWhiteSpace(product.IntervalUnit))
                    throw BillingException.InvalidResponse();
                available.Add(product);
            }
        }
        return available;
    }

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        // listCustomers explicitly supports searching by reference and returning an empty array.
        // Require an exact match; never attach a shopper to a fuzzy search result or to an email match.
        var matches = await ListPagesAsync<CustomerEnvelope>("listCustomers", $"customers.json?q={Uri.EscapeDataString(reference)}", ct);
        MaxioCustomer? customer = null;
        foreach (var match in matches)
        {
            if (match?.Customer?.Reference != reference) continue;
            if (customer is not null || match.Customer.Id <= 0) throw BillingException.InvalidResponse();
            customer = match.Customer;
        }
        return customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(NewMaxioCustomer customer, CancellationToken ct)
    {
        var result = await SendAsync<CustomerEnvelope>("createCustomer", HttpMethod.Post, "customers.json",
            HttpStatusCode.OK, ct, new CreateCustomerEnvelope(customer));
        if (result?.Customer is not { Id: > 0 } created || created.Reference != customer.Reference)
            throw BillingException.InvalidResponse();
        return created;
    }

    public async Task<IReadOnlyList<SubscriptionEnvelope>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken ct)
        => await SendAsync<SubscriptionEnvelope[]>("listCustomerSubscriptions", HttpMethod.Get,
            $"customers/{customerId.ToString(CultureInfo.InvariantCulture)}/subscriptions.json", HttpStatusCode.OK, ct)
            ?? throw BillingException.InvalidResponse();

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken ct)
    {
        var result = await SendAsync<SubscriptionEnvelope>("findSubscription", HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", HttpStatusCode.OK, ct, allowNotFound: true);
        return result is null ? null : result.Subscription ?? throw BillingException.InvalidResponse();
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(NewMaxioSubscription subscription, CancellationToken ct)
        => (await SendAsync<SubscriptionEnvelope>("createSubscription", HttpMethod.Post, "subscriptions.json",
            HttpStatusCode.Created, ct, new CreateSubscriptionEnvelope(subscription)))?.Subscription
            ?? throw BillingException.InvalidResponse();

    private async Task<List<T>> ListPagesAsync<T>(string operation, string path, CancellationToken ct) where T : class
    {
        const int pageSize = 100;
        var entries = new List<T>();
        for (int page = 1; page <= 1000; page++)
        {
            var results = await SendAsync<T[]>(operation, HttpMethod.Get,
                FormattableString.Invariant($"{path}&page={page}&per_page={pageSize}"), HttpStatusCode.OK, ct)
                ?? throw BillingException.InvalidResponse();
            entries.AddRange(results);
            if (results.Length < pageSize) return entries;
        }
        throw BillingException.InvalidResponse();
    }

    private async Task<T?> SendAsync<T>(string operation, HttpMethod method, string path, HttpStatusCode expected,
        CancellationToken ct, object? payload = null, bool allowNotFound = false) where T : class
    {
        var config = options.Value;
        var address = config.GetBaseAddress();
        if (address is null || string.IsNullOrWhiteSpace(config.ApiKey) || string.IsNullOrWhiteSpace(config.ProductFamilyHandle))
            throw BillingException.Unavailable();

        // Keep the override's path prefix whether or not it ends in a slash.
        using var request = new HttpRequestMessage(method, address + (address.EndsWith('/') ? "" : "/") + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(config.ApiKey + ":x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (payload is not null) request.Content = JsonContent.Create(payload, options: Json);

        try
        {
            using var response = await http.SendAsync(request, ct);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (response.StatusCode == expected)
                return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw BillingException.InvalidResponse();

            logger.LogWarning("Maxio {Operation} returned HTTP {StatusCode}.", operation, (int)response.StatusCode);
            if (method == HttpMethod.Post && response.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                var errors = await response.Content.ReadFromJsonAsync<MaxioErrors>(Json, ct);
                if (errors?.Errors.ValueKind == JsonValueKind.Array ||
                    (operation == "createCustomer" && errors?.Errors.ValueKind == JsonValueKind.Object))
                    throw new BillingException(StatusCodes.Status422UnprocessableEntity, "Billing rejected the enrollment request.");
            }
            if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
                throw BillingException.Unavailable();
            throw BillingException.InvalidResponse();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Maxio {Operation} timed out.", operation);
            throw BillingException.Unavailable();
        }
        catch (HttpRequestException)
        {
            logger.LogWarning("Maxio {Operation} could not be reached or its response was too large.", operation);
            throw BillingException.Unavailable();
        }
        catch (JsonException)
        {
            logger.LogWarning("Maxio {Operation} returned invalid JSON.", operation);
            throw BillingException.InvalidResponse();
        }
    }
}

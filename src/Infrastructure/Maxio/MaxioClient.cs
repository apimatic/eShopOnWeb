using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioClient
{
    private const int PageSize = 200;
    private const int PageLimit = 1_000;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _http = http;
        _options = options.Value;
        _logger = logger;
        _http.BaseAddress = _options.GetBaseAddress();
    }

    public async Task<MaxioSite> ReadSiteAsync(CancellationToken ct) =>
        (await SendAsync<SiteEnvelope>(HttpMethod.Get, "site.json", ct))?.Site ?? throw InvalidResponse();

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken ct)
    {
        EnsureConfigured();
        var path = $"product_families/handle:{Uri.EscapeDataString(_options.ProductFamilyHandle!)}/products.json?";
        return await ListAsync<ProductEnvelope, MaxioProduct>(path, row => row.Product, ct);
    }

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var result = await SendAsync<CustomerEnvelope>(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", ct, allowNotFound: true);
        return result is null ? null : result.Customer ?? throw InvalidResponse();
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(string reference, string email, CancellationToken ct) =>
        (await SendAsync<CustomerEnvelope>(HttpMethod.Post, "customers.json", ct, new
        {
            customer = new { first_name = "eShop", last_name = "Shopper", email, reference }
        }))?.Customer ?? throw InvalidResponse();

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken ct)
    {
        var result = await SendAsync<SubscriptionEnvelope>(HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", ct, allowNotFound: true);
        return result is null ? null : result.Subscription ?? throw InvalidResponse();
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(string reference, string productHandle,
        long customerId, string collectionMethod, CancellationToken ct) =>
        (await SendAsync<SubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", ct, new
        {
            uniqueness_token = reference,
            subscription = new
            {
                reference, customer_id = customerId, product_handle = productHandle,
                payment_collection_method = collectionMethod
            }
        }))?.Subscription ?? throw InvalidResponse();

    public Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken ct) =>
        ListAsync<SubscriptionEnvelope, MaxioSubscription>(FormattableString.Invariant($"subscriptions.json?customer_id={customerId}&"),
            row => row.Subscription, ct);

    private async Task<IReadOnlyList<TModel>> ListAsync<TEnvelope, TModel>(string path,
        Func<TEnvelope, TModel?> unwrap, CancellationToken ct) where TEnvelope : class where TModel : class
    {
        var results = new List<TModel>();
        for (var page = 1; page <= PageLimit; page++)
        {
            var rows = await SendAsync<TEnvelope[]>(HttpMethod.Get,
                path + FormattableString.Invariant($"page={page}&per_page={PageSize}"), ct) ?? throw InvalidResponse();
            if (rows.Length == 0) return results;
            foreach (var row in rows)
            {
                results.Add(row is null ? throw InvalidResponse() : unwrap(row) ?? throw InvalidResponse());
            }
        }
        throw InvalidResponse();
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, CancellationToken ct, object? body = null,
        bool allowNotFound = false) where T : class
    {
        EnsureConfigured();
        // Append API routes to an optional base path without changing the configured BaseAddress.
        var address = new Uri($"{_http.BaseAddress!.AbsoluteUri.TrimEnd('/')}/{path}");
        using var request = new HttpRequestMessage(method, address);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:X")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                // Never log request data, credentials, lookup references, or Maxio's response body.
                _logger.LogWarning("Maxio returned HTTP {StatusCode} for a {Method} request.", (int)response.StatusCode, method);
                throw new MaxioException(response.StatusCode switch
                {
                    HttpStatusCode.Conflict when method == HttpMethod.Post => MaxioFailure.Conflict,
                    HttpStatusCode.UnprocessableEntity when method == HttpMethod.Post => MaxioFailure.Rejected,
                    HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError => MaxioFailure.Unavailable,
                    _ => MaxioFailure.InvalidResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw InvalidResponse();
        }
        catch (HttpRequestException)
        {
            throw new MaxioException(MaxioFailure.Unavailable);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MaxioException(MaxioFailure.Timeout);
        }
        catch (JsonException)
        {
            throw InvalidResponse();
        }
    }

    private void EnsureConfigured()
    {
        if (_http.BaseAddress is null || string.IsNullOrWhiteSpace(_options.ApiKey) ||
            string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new MaxioException(MaxioFailure.NotConfigured);
        }
    }

    private static MaxioException InvalidResponse() => new(MaxioFailure.InvalidResponse);

    private sealed record SiteEnvelope(MaxioSite? Site);
    private sealed record ProductEnvelope(MaxioProduct? Product);
    private sealed record CustomerEnvelope(MaxioCustomer? Customer);
    private sealed record SubscriptionEnvelope(MaxioSubscription? Subscription);
}

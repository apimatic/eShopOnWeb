using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioClient
{
    private const int PageSize = 200;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient _http;
    private readonly ILogger<MaxioClient> _logger;
    internal string Family { get; }

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _http = http;
        _logger = logger;
        Family = options.Value.ProductFamilyHandle ?? "";
    }

    internal async Task<Site> GetSiteAsync(CancellationToken ct)
    {
        var result = await SendAsync<SiteResponse>("site.json", ct);
        return result.Site is { Currency.Length: > 0 } site ? site : throw InvalidResponse();
    }

    internal async Task<List<Product>> ListProductsAsync(CancellationToken ct)
    {
        var path = $"product_families/handle:{Uri.EscapeDataString(Family)}/products.json";
        var products = new List<Product>();
        for (var page = 1; ; page++)
        {
            var items = await SendAsync<ProductResponse[]>($"{path}?page={page}&per_page={PageSize}", ct);
            products.AddRange(items.Select(item => item?.Product ?? throw InvalidResponse()));
            if (items.Length < PageSize)
                return products;
        }
    }

    internal async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var result = await SendOrDefaultAsync<CustomerResponse>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", ct);
        return result == null ? null : VerifyCustomer(result.Customer, reference);
    }

    internal async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        // Identity stores no given or family name. Maxio requires both.
        var body = new { customer = new { first_name = "eShop", last_name = "Shopper", email, reference } };
        var result = await SendAsync<CustomerResponse>("customers.json", ct, body);
        return VerifyCustomer(result.Customer, reference);
    }

    internal async Task<IEnumerable<MaxioSubscription>> ListSubscriptionsAsync(Customer customer, CancellationToken ct)
    {
        var items = await SendAsync<SubscriptionResponse[]>($"customers/{customer.Id}/subscriptions.json", ct);
        return items.Select(item => VerifySubscription(item, customer));
    }

    internal async Task<MaxioSubscription> CreateSubscriptionAsync(Customer customer, string handle,
        string reference, string collectionMethod, CancellationToken ct)
    {
        var body = new
        {
            subscription = new
            {
                customer_id = customer.Id,
                product_handle = handle,
                payment_collection_method = collectionMethod,
                reference
            }
        };
        var result = await SendAsync<SubscriptionResponse>("subscriptions.json", ct, body);
        return VerifySubscription(result, customer);
    }

    private static Customer VerifyCustomer(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference ? customer : throw InvalidResponse();

    private static MaxioSubscription VerifySubscription(SubscriptionResponse? item, Customer customer)
    {
        if (item?.Subscription is not { Id: > 0, State.Length: > 0 } subscription ||
            subscription.Customer != customer)
            throw InvalidResponse();

        return subscription;
    }

    private async Task<T> SendAsync<T>(string path, CancellationToken ct, object? body = null) where T : class =>
        await SendOrDefaultAsync<T>(path, ct, body) ?? throw InvalidResponse();

    private async Task<T?> SendOrDefaultAsync<T>(string path, CancellationToken ct, object? body = null) where T : class
    {
        if (_http.BaseAddress == null || _http.DefaultRequestHeaders.Authorization == null ||
            string.IsNullOrWhiteSpace(Family))
            throw new MaxioException(MaxioFailure.Unavailable);

        // Preserve a path prefix in the configured API base, even without a trailing slash.
        var url = $"{_http.BaseAddress.AbsoluteUri.TrimEnd('/')}/{path}";
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
        if (body != null)
            request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return null;

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Maxio {Operation} returned HTTP {Status}", typeof(T).Name, (int)response.StatusCode);
                // Both Customer-Error-Response and Error-List-Response can contain PII.
                // Reconcile by reference, never by matching (or echoing) error messages.
                throw new MaxioException(response.StatusCode switch
                {
                    HttpStatusCode.UnprocessableEntity when body != null => MaxioFailure.Rejected,
                    HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => MaxioFailure.Unavailable,
                    _ => MaxioFailure.InvalidResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw InvalidResponse();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MaxioException(MaxioFailure.Timeout);
        }
        catch (HttpRequestException)
        {
            throw new MaxioException(MaxioFailure.Unavailable);
        }
        catch (JsonException)
        {
            throw InvalidResponse();
        }
    }

    internal static MaxioException InvalidResponse() => new(MaxioFailure.InvalidResponse);
}

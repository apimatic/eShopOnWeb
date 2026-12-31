using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class MaxioClient
{
    private const int PageSize = 200;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _http = http;
        _logger = logger;
        var settings = options.Value;
        _http.BaseAddress = settings.GetBaseAddress();
        _http.Timeout = TimeSpan.FromSeconds(15);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:x")));
        ProductFamilyHandle = settings.ProductFamilyHandle!;
    }

    public string ProductFamilyHandle { get; }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken)
    {
        var path = $"product_families/handle:{Uri.EscapeDataString(ProductFamilyHandle)}/products.json";
        var products = await ListAsync<MaxioProductResponse>(path, cancellationToken);
        return products.Select(item => item?.Product ?? throw MaxioException.InvalidResponse()).ToArray();
    }

    public async Task<MaxioProduct?> FindProductAsync(string handle, CancellationToken cancellationToken)
    {
        var path = $"products/handle/{Uri.EscapeDataString(handle)}.json";
        var response = await GetAsync<MaxioProductResponse>(path, cancellationToken, allowNotFound: true);
        return response is null ? null : response.Product ?? throw MaxioException.InvalidResponse();
    }

    public async Task<string> ReadCurrencyAsync(CancellationToken cancellationToken)
    {
        var response = await GetAsync<MaxioSiteResponse>("site.json", cancellationToken);
        return response?.Site?.Currency is { Length: > 0 } currency
            ? currency : throw MaxioException.InvalidResponse();
    }

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await GetAsync<MaxioCustomerResponse>(path, cancellationToken, allowNotFound: true);
        return response is null ? null : response.Customer ?? throw MaxioException.InvalidResponse();
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(string reference, string email, CancellationToken cancellationToken)
    {
        // The Identity model provides an email address and Maxio requires both name fields.
        var body = new { Customer = new { Reference = reference, Email = email, FirstName = "eShopOnWeb", LastName = "Shopper" } };
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Post, "customers.json", cancellationToken, body);
        return response?.Customer ?? throw MaxioException.InvalidResponse();
    }

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await GetAsync<MaxioSubscriptionResponse>(path, cancellationToken, allowNotFound: true);
        return response is null ? null : response.Subscription ?? throw MaxioException.InvalidResponse();
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(long customerId, string handle, string reference,
        CancellationToken cancellationToken)
    {
        // Remittance invoices the recurring charge without a stored payment profile.
        var body = new
        {
            Subscription = new { CustomerId = customerId, ProductHandle = handle, Reference = reference, PaymentCollectionMethod = "remittance" }
        };
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Post, "subscriptions.json", cancellationToken, body);
        return response?.Subscription ?? throw MaxioException.InvalidResponse();
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var path = FormattableString.Invariant($"subscriptions.json?customer_id={customerId}");
        var subscriptions = await ListAsync<MaxioSubscriptionResponse>(path, cancellationToken);
        return subscriptions.Select(item => item?.Subscription ?? throw MaxioException.InvalidResponse()).ToArray();
    }

    private async Task<List<T>> ListAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        var items = new List<T>();
        var separator = path.Contains('?') ? '&' : '?';
        for (var pageNumber = 1; ; pageNumber++)
        {
            var pagePath = FormattableString.Invariant($"{path}{separator}page={pageNumber}&per_page={PageSize}");
            var page = await GetAsync<List<T>>(pagePath, cancellationToken) ?? throw MaxioException.InvalidResponse();
            items.AddRange(page);
            if (page.Count < PageSize)
            {
                return items;
            }
        }
    }

    private Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken, bool allowNotFound = false) where T : class =>
        SendAsync<T>(HttpMethod.Get, path, cancellationToken, allowNotFound: allowNotFound);

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, CancellationToken cancellationToken,
        object? body = null, bool allowNotFound = false) where T : class
    {
        // Keep any path prefix supplied by the configuration override.
        var address = new Uri($"{_http.BaseAddress!.AbsoluteUri.TrimEnd('/')}/{path}");
        using var request = new HttpRequestMessage(method, address);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: JsonOptions);
        }

        try
        {
            using var response = await _http.SendAsync(request, cancellationToken);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Maxio returned HTTP {StatusCode} for a {Method} request.", (int)response.StatusCode, method);
                var statusCode = response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                    ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status502BadGateway;
                throw new MaxioException(statusCode, "Maxio could not complete the billing request.", response.StatusCode);
            }

            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
                ?? throw MaxioException.InvalidResponse();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioException(StatusCodes.Status504GatewayTimeout, "Maxio did not respond in time.");
        }
        catch (HttpRequestException)
        {
            throw new MaxioException(StatusCodes.Status502BadGateway, "Maxio could not be reached.");
        }
        catch (JsonException)
        {
            throw MaxioException.InvalidResponse();
        }
    }
}

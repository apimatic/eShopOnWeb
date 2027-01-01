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
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class MaxioClient
{
    private const int PageSize = 200;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    // Maxio allows four concurrent calls per site. All clients in this host share these slots.
    private static readonly SemaphoreSlim RequestSlots = new(4);

    private readonly HttpClient _http;
    private readonly MaxioOptions _options;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
    {
        _http = http;
        _options = options.Value;
        _http.Timeout = TimeSpan.FromSeconds(20);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (GetBaseAddress(_options) is { } baseAddress && !string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            _http.BaseAddress = baseAddress;
            var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes(_options.ApiKey + ":X"));
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        }
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw ConfigurationError();
        }

        var family = Uri.EscapeDataString(_options.ProductFamilyHandle);
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var path = FormattableString.Invariant($"product_families/handle:{family}/products.json?per_page={PageSize}&page={page}");
            var batch = await SendAsync<MaxioProductResponse[]>(HttpMethod.Get, path, cancellationToken);
            foreach (var item in batch!)
            {
                products.Add(item.Product);
            }

            if (batch.Length < PageSize)
            {
                return products;
            }
        }
    }

    public async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        var result = await SendAsync<MaxioSiteResponse>(HttpMethod.Get, "site.json", cancellationToken);
        return result?.Site is { } site && !string.IsNullOrWhiteSpace(site.Currency)
            ? site : throw new MaxioException("Billing service did not return site settings.");
    }

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var result = await SendAsync<MaxioCustomerResponse>(HttpMethod.Get, path, cancellationToken, allowNotFound: true);
        return result?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(string reference, string email, CancellationToken cancellationToken)
    {
        // Identity stores email but has no shopper name fields. Maxio requires both names.
        var payload = new { Customer = new { FirstName = "eShopOnWeb", LastName = "Shopper", Email = email, Reference = reference } };
        var result = await SendAsync<MaxioCustomerResponse>(HttpMethod.Post, "customers.json", cancellationToken, payload);
        return result!.Customer;
    }

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var result = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Get, path, cancellationToken, allowNotFound: true);
        return result?.Subscription;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(long customerId, string productHandle, string reference,
        string paymentCollectionMethod, CancellationToken cancellationToken)
    {
        var payload = new
        {
            Subscription = new
            {
                CustomerId = customerId,
                ProductHandle = productHandle,
                Reference = reference,
                PaymentCollectionMethod = paymentCollectionMethod
            },
            UniquenessToken = reference
        };
        var result = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Post, "subscriptions.json", cancellationToken, payload);
        return result!.Subscription;
    }

    public async Task<MaxioSubscriptionResponse[]> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var path = FormattableString.Invariant($"customers/{customerId}/subscriptions.json");
        return (await SendAsync<MaxioSubscriptionResponse[]>(HttpMethod.Get, path, cancellationToken))!;
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, CancellationToken cancellationToken,
        object? payload = null, bool allowNotFound = false) where T : class
    {
        if (_http.BaseAddress is not { } address || string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw ConfigurationError();
        }

        // Keep a configured path prefix with or without a trailing slash.
        var requestUri = new Uri(address.AbsoluteUri.TrimEnd('/') + "/" + path);
        using var request = new HttpRequestMessage(method, requestUri);
        if (payload is not null)
        {
            request.Content = JsonContent.Create(payload, options: JsonOptions);
        }

        await RequestSlots.WaitAsync(cancellationToken);
        try
        {
            using var response = await _http.SendAsync(request, cancellationToken);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var retryAfter = response.Headers.RetryAfter?.ToString() ?? "120";
                throw new MaxioException("Billing service is busy. Try again later.", StatusCodes.Status503ServiceUnavailable,
                    response.StatusCode, retryAfter);
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new MaxioException("Billing service could not complete the request.", upstreamStatusCode: response.StatusCode);
            }

            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
                ?? throw new MaxioException("Billing service returned an empty response.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioException("Billing service timed out.", StatusCodes.Status504GatewayTimeout);
        }
        catch (HttpRequestException)
        {
            throw new MaxioException("Billing service could not be reached.");
        }
        catch (JsonException)
        {
            throw new MaxioException("Billing service returned an invalid response.");
        }
        finally
        {
            RequestSlots.Release();
        }
    }

    private static Uri? GetBaseAddress(MaxioOptions options)
    {
        var url = options.BaseUrl;
        if (string.IsNullOrEmpty(url) && options.Subdomain is { } subdomain
            && !subdomain.Contains('.') && Uri.CheckHostName(subdomain) == UriHostNameType.Dns)
        {
            url = $"https://{subdomain}.chargify.com/";
        }

        return Uri.TryCreate(url, UriKind.Absolute, out var address)
            && (address.Scheme == Uri.UriSchemeHttps || address.Scheme == Uri.UriSchemeHttp)
            && address.UserInfo.Length == 0 && address.Query.Length == 0 && address.Fragment.Length == 0
            ? address : null;
    }

    private static MaxioException ConfigurationError() =>
        new("Billing service is unavailable.", StatusCodes.Status503ServiceUnavailable);
}

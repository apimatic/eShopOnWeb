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

public sealed class MaxioClient
{
    private const int PageSize = 200;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    private readonly MaxioOptions _options;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
    {
        _http = http;
        _options = options.Value;
        _http.Timeout = TimeSpan.FromSeconds(20);
    }

    internal async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle!);
        var products = new List<MaxioProduct>();
        for (int page = 1; ; page++)
        {
            var path = $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}&include_archived=false";
            var batch = await SendAsync<MaxioProductResponse[]>(HttpMethod.Get, path, cancellationToken);
            if (batch is null)
            {
                throw MaxioException.InvalidResponse();
            }

            foreach (var item in batch)
            {
                products.Add(item?.Product ?? throw MaxioException.InvalidResponse());
            }

            if (batch.Length < PageSize)
            {
                return products;
            }
        }
    }

    internal async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSiteResponse>(HttpMethod.Get, "site.json", cancellationToken);
        var site = response?.Site;
        return string.IsNullOrWhiteSpace(site?.Currency) ? throw MaxioException.InvalidResponse() : site;
    }

    internal async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Get, LookupPath("customers", reference),
            cancellationToken, allowNotFound: true);
        return response is null ? null : response.Customer ?? throw MaxioException.InvalidResponse();
    }

    internal async Task<MaxioCustomer> CreateCustomerAsync(string reference, string email, string firstName,
        string lastName, string uniquenessToken, CancellationToken cancellationToken)
    {
        var payload = new
        {
            Customer = new { Reference = reference, Email = email, FirstName = firstName, LastName = lastName },
            UniquenessToken = uniquenessToken
        };
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Post, "customers.json", cancellationToken, payload);
        return response?.Customer ?? throw MaxioException.InvalidResponse();
    }

    internal async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Get, LookupPath("subscriptions", reference),
            cancellationToken, allowNotFound: true);
        return response is null ? null : response.Subscription ?? throw MaxioException.InvalidResponse();
    }

    internal async Task<MaxioSubscription> CreateSubscriptionAsync(long customerId, string productHandle,
        string reference, string uniquenessToken, string paymentCollectionMethod, CancellationToken cancellationToken)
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
            UniquenessToken = uniquenessToken
        };
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Post, "subscriptions.json",
            cancellationToken, payload);
        return response?.Subscription ?? throw MaxioException.InvalidResponse();
    }

    internal async Task<MaxioSubscriptionResponse[]> ListCustomerSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken) =>
        await SendAsync<MaxioSubscriptionResponse[]>(HttpMethod.Get, $"customers/{customerId}/subscriptions.json",
            cancellationToken) ?? throw MaxioException.InvalidResponse();

    private static string LookupPath(string resource, string reference) =>
        $"{resource}/lookup.json?reference={Uri.EscapeDataString(reference)}";

    private void EnsureConfigured()
    {
        if (_http.BaseAddress is not null)
        {
            return;
        }

        var baseUrl = _options.BaseUrl;
        if (string.IsNullOrEmpty(baseUrl) && !string.IsNullOrWhiteSpace(_options.Subdomain) &&
            Uri.CheckHostName(_options.Subdomain) == UriHostNameType.Dns && !_options.Subdomain.Contains('.'))
        {
            baseUrl = $"https://{_options.Subdomain}.chargify.com";
        }

        if (string.IsNullOrWhiteSpace(_options.ApiKey) || string.IsNullOrWhiteSpace(_options.ProductFamilyHandle) ||
            !Uri.TryCreate(baseUrl, UriKind.Absolute, out var address) ||
            (address.Scheme != Uri.UriSchemeHttps && address.Scheme != Uri.UriSchemeHttp) ||
            address.UserInfo.Length != 0 || address.Query.Length != 0 || address.Fragment.Length != 0)
        {
            throw new MaxioException(StatusCodes.Status503ServiceUnavailable, "Subscription billing is unavailable.");
        }

        _http.BaseAddress = address;
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:X"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, CancellationToken cancellationToken,
        object? payload = null, bool allowNotFound = false) where T : class
    {
        EnsureConfigured();
        var baseUrl = _http.BaseAddress!.AbsoluteUri;
        var separator = baseUrl.EndsWith('/') ? "" : "/";
        using var request = new HttpRequestMessage(method, baseUrl + separator + path);
        if (payload is not null)
        {
            request.Content = JsonContent.Create(payload, options: JsonOptions);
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
                throw ToException(response, method);
            }

            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
                ?? throw MaxioException.InvalidResponse();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioException(StatusCodes.Status504GatewayTimeout, "The billing service did not respond in time.");
        }
        catch (HttpRequestException)
        {
            throw new MaxioException(StatusCodes.Status502BadGateway, "The billing service could not be reached.");
        }
        catch (JsonException)
        {
            throw MaxioException.InvalidResponse();
        }
    }

    private static MaxioException ToException(HttpResponseMessage response, HttpMethod method)
    {
        var status = response.StatusCode;
        if (status == HttpStatusCode.TooManyRequests)
        {
            var retryAfter = response.Headers.RetryAfter;
            var delay = retryAfter?.Delta ?? (retryAfter?.Date - DateTimeOffset.UtcNow);
            var seconds = (int)Math.Clamp(Math.Ceiling(delay?.TotalSeconds ?? 120), 1, int.MaxValue);
            return new MaxioException(StatusCodes.Status503ServiceUnavailable, "The billing service is busy. Try again shortly.",
                status, seconds);
        }

        if (method == HttpMethod.Post && status == HttpStatusCode.Conflict)
        {
            return new MaxioException(StatusCodes.Status409Conflict, "The billing request is already being processed. Try again shortly.", status);
        }

        if (method == HttpMethod.Post && status == HttpStatusCode.UnprocessableEntity)
        {
            return new MaxioException(StatusCodes.Status422UnprocessableEntity, "The billing service could not accept the enrollment details.", status);
        }

        return new MaxioException(StatusCodes.Status502BadGateway, "The billing service could not complete the request.", status);
    }
}

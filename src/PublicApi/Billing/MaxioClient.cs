using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _http;
    private readonly MaxioOptions _options;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
    {
        _http = http;
        _options = options.Value;
        _http.BaseAddress = _options.GetBaseAddress();
    }

    internal async Task<IReadOnlyList<MaxioProduct>> GetProductsAsync(CancellationToken cancellationToken)
    {
        const int pageSize = 200;
        var products = new List<MaxioProduct>();
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle ?? "");
        for (var page = 1; ; page++)
        {
            var batch = await RequireAsync<MaxioProductResponse[]>(HttpMethod.Get,
                $"product_families/handle:{family}/products.json?page={page}&per_page={pageSize}",
                "list products", cancellationToken);
            products.AddRange(batch.Select(item => item.Product));
            if (batch.Length < pageSize)
            {
                return products;
            }
        }
    }

    internal async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        var site = await RequireAsync<MaxioSiteResponse>(HttpMethod.Get, "site.json", "read site", cancellationToken);
        return site.Site;
    }

    internal async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", "find customer",
            cancellationToken, allowNotFound: true);
        return response?.Customer;
    }

    internal async Task<MaxioCustomer> CreateCustomerAsync(string reference, string email, CancellationToken cancellationToken)
    {
        var body = new
        {
            Customer = new { Reference = reference, Email = email, FirstName = "eShopOnWeb", LastName = "Shopper" },
            UniquenessToken = reference
        };
        var response = await RequireAsync<MaxioCustomerResponse>(HttpMethod.Post, "customers.json",
            "create customer", cancellationToken, body);
        return response.Customer;
    }

    internal async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", "find subscription",
            cancellationToken, allowNotFound: true);
        return response?.Subscription;
    }

    internal async Task<MaxioSubscription> CreateSubscriptionAsync(string reference, string productHandle, long customerId,
        MaxioSite site, CancellationToken cancellationToken)
    {
        var body = new
        {
            Subscription = new
            {
                Reference = reference,
                ProductHandle = productHandle,
                CustomerId = customerId,
                // Maxio exposes the hierarchy setting on sites using Relationship Invoicing.
                PaymentCollectionMethod = site.CustomerHierarchyEnabled.HasValue ? "remittance" : "invoice",
                ReceivesInvoiceEmails = site.Test ? "false" : null
            },
            UniquenessToken = reference
        };
        var response = await RequireAsync<MaxioSubscriptionResponse>(HttpMethod.Post, "subscriptions.json",
            "create subscription", cancellationToken, body);
        return response.Subscription;
    }

    internal async Task<IReadOnlyList<MaxioSubscription>> GetSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var response = await RequireAsync<MaxioSubscriptionResponse[]>(HttpMethod.Get,
            $"customers/{customerId}/subscriptions.json", "list customer subscriptions", cancellationToken);
        return response.Select(item => item.Subscription).ToArray();
    }

    internal async Task<MaxioSubscription> ReadSubscriptionAsync(long subscriptionId, CancellationToken cancellationToken)
    {
        var response = await RequireAsync<MaxioSubscriptionResponse>(HttpMethod.Get,
            $"subscriptions/{subscriptionId}.json", "read subscription", cancellationToken);
        return response.Subscription;
    }

    private async Task<T> RequireAsync<T>(HttpMethod method, string path, string operation,
        CancellationToken cancellationToken, object? body = null) where T : class
    {
        return (await SendAsync<T>(method, path, operation, cancellationToken, body))!;
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, string operation,
        CancellationToken cancellationToken, object? body = null, bool allowNotFound = false) where T : class
    {
        if (_http.BaseAddress is null || string.IsNullOrWhiteSpace(_options.ApiKey)
            || string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new MaxioException(HttpStatusCode.ServiceUnavailable, "validate configuration");
        }

        var baseUrl = _http.BaseAddress.AbsoluteUri;
        var requestUrl = baseUrl.EndsWith('/') ? baseUrl + path : $"{baseUrl}/{path}";
        using var request = new HttpRequestMessage(method, requestUrl);
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:X"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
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
                throw new MaxioException(response.StatusCode, operation, response.Headers.RetryAfter?.ToString());
            }

            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
                ?? throw new MaxioException(HttpStatusCode.BadGateway, operation);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioException(HttpStatusCode.GatewayTimeout, operation);
        }
        catch (HttpRequestException)
        {
            throw new MaxioException(HttpStatusCode.ServiceUnavailable, operation);
        }
        catch (JsonException)
        {
            throw new MaxioException(HttpStatusCode.BadGateway, operation);
        }
    }
}

internal sealed class MaxioException(HttpStatusCode status, string operation, string? retryAfter = null) : Exception
{
    public HttpStatusCode Status { get; } = status;
    public string Operation { get; } = operation;
    public string? RetryAfter { get; } = retryAfter;
}

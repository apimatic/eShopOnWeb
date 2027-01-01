using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioClient(HttpClient httpClient, IOptions<MaxioOptions> options)
{
    private const int PageSize = 200;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly MaxioOptions _options = options.Value;

    internal async Task<string> GetCurrencyAsync(CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSiteResponse>(HttpMethod.Get, "site.json", cancellationToken);
        return response?.Site?.Currency ?? throw new MaxioRequestException();
    }

    internal async IAsyncEnumerable<MaxioProduct> GetProductsAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle ?? "");
        for (var page = 1; ; page++)
        {
            var path = FormattableString.Invariant(
                $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}");
            var batch = await SendAsync<MaxioProductResponse[]>(HttpMethod.Get, path, cancellationToken)
                ?? throw new MaxioRequestException();

            foreach (var item in batch)
            {
                yield return item.Product ?? throw new MaxioRequestException();
            }

            if (batch.Length < PageSize)
            {
                yield break;
            }
        }
    }

    internal async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            cancellationToken, allowNotFound: true);

        return response is null ? null : RequireCustomer(response, reference);
    }

    internal async Task<MaxioCustomer> CreateCustomerAsync(
        string reference, string email, CancellationToken cancellationToken)
    {
        var payload = new
        {
            // Identity stores an email address and does not have name fields.
            customer = new { first_name = "eShop", last_name = "Shopper", email, reference },
            uniqueness_token = reference
        };
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Post, "customers.json",
            cancellationToken, payload);

        return RequireCustomer(response, reference);
    }

    internal async Task<MaxioSubscription?> FindSubscriptionAsync(
        long customerId, string reference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}",
            cancellationToken, allowNotFound: true);

        return response is null ? null : RequireSubscription(response, customerId, reference);
    }

    internal async Task<MaxioSubscription> CreateSubscriptionAsync(
        long customerId, string productHandle, string reference, CancellationToken cancellationToken)
    {
        var payload = new
        {
            subscription = new
            {
                customer_id = customerId,
                product_handle = productHandle,
                payment_collection_method = "remittance",
                reference
            },
            uniqueness_token = reference
        };
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Post, "subscriptions.json",
            cancellationToken, payload);

        return RequireSubscription(response, customerId, reference);
    }

    internal async Task<MaxioSubscription[]> GetSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var path = FormattableString.Invariant($"customers/{customerId}/subscriptions.json");
        var response = await SendAsync<MaxioSubscriptionResponse[]>(HttpMethod.Get, path, cancellationToken)
            ?? throw new MaxioRequestException();

        return Array.ConvertAll(response, item => RequireSubscription(item, customerId));
    }

    private static MaxioCustomer RequireCustomer(MaxioCustomerResponse? response, string reference)
    {
        return response?.Customer is { Id: > 0 } customer && customer.Reference == reference
            ? customer
            : throw new MaxioRequestException();
    }

    private static MaxioSubscription RequireSubscription(
        MaxioSubscriptionResponse? response, long customerId, string? reference = null)
    {
        return response?.Subscription is { Id: > 0 } subscription &&
               subscription.Customer?.Id == customerId &&
               (reference is null || subscription.Reference == reference)
            ? subscription
            : throw new MaxioRequestException();
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, CancellationToken cancellationToken,
        object? payload = null, bool allowNotFound = false) where T : class
    {
        using var request = new HttpRequestMessage(method, new Uri(GetBaseUrl() + path));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:X"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        if (payload is not null)
        {
            request.Content = JsonContent.Create(payload, options: JsonOptions);
        }

        try
        {
            using var response = await httpClient.SendAsync(request, cancellationToken);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new MaxioRequestException(response.StatusCode);
            }

            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
                ?? throw new MaxioRequestException();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioRequestException();
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or NotSupportedException)
        {
            throw new MaxioRequestException();
        }
    }

    private string GetBaseUrl()
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey) ||
            string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new MaxioRequestException(configurationError: true);
        }

        var baseUrl = _options.BaseUrl;
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            var subdomain = _options.Subdomain;
            if (string.IsNullOrWhiteSpace(subdomain) || subdomain.Contains('.') ||
                Uri.CheckHostName(subdomain) != UriHostNameType.Dns)
            {
                throw new MaxioRequestException(configurationError: true);
            }

            baseUrl = $"https://{subdomain}.chargify.com";
        }

        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var address) ||
            address.Scheme is not ("https" or "http") ||
            address.UserInfo.Length > 0 || address.Query.Length > 0 || address.Fragment.Length > 0)
        {
            throw new MaxioRequestException(configurationError: true);
        }

        return baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/";
    }
}

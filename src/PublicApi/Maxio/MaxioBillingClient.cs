using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode)
        : base($"Maxio returned HTTP {(int)statusCode}.")
    {
        StatusCode = statusCode;
    }

    public HttpStatusCode StatusCode { get; }
}

public sealed class MaxioBillingClient
{
    private readonly HttpClient _httpClient;
    private readonly string _productFamilyHandle;

    public MaxioBillingClient(HttpClient httpClient, IOptions<MaxioOptions> options)
    {
        var settings = options.Value;
        var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl)
            ? $"https://{settings.Subdomain}.chargify.com/"
            : settings.BaseUrl.TrimEnd('/') + "/";
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri) || baseUri.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTPS URL.");
        }

        _httpClient = httpClient;
        _httpClient.BaseAddress = baseUri;
        _httpClient.Timeout = TimeSpan.FromSeconds(30);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{settings.ApiKey}:X"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        _productFamilyHandle = settings.ProductFamilyHandle;
    }

    public async Task<IReadOnlyList<MaxioProduct>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var family = Uri.EscapeDataString($"handle:{_productFamilyHandle}");
        var plans = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var response = await SendAsync<List<MaxioProductEnvelope>>(
                HttpMethod.Get,
                $"product_families/{family}/products.json?page={page}&per_page=200",
                null,
                cancellationToken);
            if (response is null || response.Count == 0)
            {
                break;
            }

            plans.AddRange(response.FindAll(item => item.Product is { ArchivedAt: null, Handle: not null })
                .ConvertAll(item => item.Product!));
            if (response.Count < 200)
            {
                break;
            }
        }

        return plans;
    }

    public async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        try
        {
            return (await SendAsync<MaxioCustomerEnvelope>(HttpMethod.Get, path, null, cancellationToken)).Customer;
        }
        catch (MaxioApiException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioCustomerEnvelope>(
            HttpMethod.Post,
            "customers.json",
            new MaxioCreateCustomerRequest { Customer = customer },
            cancellationToken);

        return response.Customer ?? throw new InvalidOperationException("Maxio did not return the created customer.");
    }

    internal async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSiteEnvelope>(HttpMethod.Get, "site.json", null, cancellationToken);
        return response.Site ?? throw new InvalidOperationException("Maxio did not return site billing settings.");
    }

    public async Task<MaxioSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        try
        {
            return (await SendAsync<MaxioSubscriptionEnvelope>(HttpMethod.Get, path, null, cancellationToken)).Subscription;
        }
        catch (MaxioApiException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<MaxioSubscription> GetSubscriptionAsync(int subscriptionId, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSubscriptionEnvelope>(
            HttpMethod.Get,
            $"subscriptions/{subscriptionId}.json",
            null,
            cancellationToken);
        return response.Subscription ?? throw new InvalidOperationException("Maxio did not return the subscription.");
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        string productHandle,
        int customerId,
        string reference,
        string paymentCollectionMethod,
        CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSubscriptionEnvelope>(
            HttpMethod.Post,
            "subscriptions.json",
            new MaxioCreateSubscriptionRequest
            {
                Subscription = new MaxioCreateSubscription
                {
                    ProductHandle = productHandle,
                    CustomerId = customerId,
                    Reference = reference,
                    PaymentCollectionMethod = paymentCollectionMethod
                }
            },
            cancellationToken);
        return response.Subscription ?? throw new InvalidOperationException("Maxio did not return the created subscription.");
    }

    public async Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        var response = await SendAsync<List<MaxioSubscriptionEnvelope>>(
            HttpMethod.Get,
            $"customers/{customerId}/subscriptions.json",
            null,
            cancellationToken);
        return response is null
            ? Array.Empty<MaxioSubscription>()
            : response.FindAll(item => item.Subscription is not null).ConvertAll(item => item.Subscription!);
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new MaxioApiException(response.StatusCode);
        }

        var result = await response.Content.ReadFromJsonAsync<T>(cancellationToken: cancellationToken);
        return result ?? throw new InvalidOperationException("Maxio returned an empty response.");
    }
}

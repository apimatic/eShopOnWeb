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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioClient : IMaxioClient
{
    private const int PageSize = 100;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient httpClient, IOptions<MaxioSettings> settings, ILogger<MaxioClient> logger)
    {
        _logger = logger;

        var maxioSettings = settings.Value;
        if (string.IsNullOrWhiteSpace(maxioSettings.ApiKey))
        {
            throw new InvalidOperationException(
                "Maxio:ApiKey is not configured. Load it from the MAXIO_API_KEY environment variable into user-secrets.");
        }

        if (string.IsNullOrWhiteSpace(maxioSettings.BaseUrl) &&
            string.IsNullOrWhiteSpace(maxioSettings.Subdomain))
        {
            throw new InvalidOperationException(
                "Maxio:Subdomain is not configured and Maxio:BaseUrl was not supplied.");
        }

        _httpClient = httpClient;
        _httpClient.BaseAddress = maxioSettings.GetBaseUri();
        _httpClient.Timeout = TimeSpan.FromSeconds(30);
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{maxioSettings.ApiKey}:x")));
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("eShopOnWeb-PublicApi/1.0");
    }

    public async Task<IReadOnlyList<MaxioProductFamily>> ListProductFamiliesAsync(CancellationToken cancellationToken)
    {
        var envelopes = await GetPagedAsync<MaxioProductFamilyEnvelope>("product_families.json", cancellationToken);
        return envelopes
            .Select(e => e.ProductFamily)
            .Where(f => f is not null)
            .Select(f => f!)
            .ToList();
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsForProductFamilyAsync(long productFamilyId, CancellationToken cancellationToken)
    {
        var envelopes = await GetPagedAsync<MaxioProductEnvelope>(
            $"product_families/{productFamilyId}/products.json", cancellationToken);
        return envelopes
            .Select(e => e.Product)
            .Where(p => p is not null)
            .Select(p => p!)
            .ToList();
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var envelope = await GetOrNullAsync<MaxioCustomerEnvelope>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return envelope?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken)
    {
        var request = new MaxioCreateCustomerRequest { Customer = customer };
        var envelope = await PostAsync<MaxioCreateCustomerRequest, MaxioCustomerEnvelope>(
            "customers.json", request, cancellationToken);
        return envelope.Customer ?? throw new MaxioApiException(HttpStatusCode.UnprocessableEntity,
            "Maxio returned an empty customer payload.");
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var envelope = await GetOrNullAsync<MaxioSubscriptionEnvelope>(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return envelope?.Subscription;
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsForCustomerAsync(long customerId, CancellationToken cancellationToken)
    {
        var envelopes = await GetPagedAsync<MaxioSubscriptionEnvelope>(
            $"subscriptions.json?customer_id={customerId}", cancellationToken);
        return envelopes
            .Select(e => e.Subscription)
            .Where(s => s is not null)
            .Select(s => s!)
            .ToList();
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscription subscription, CancellationToken cancellationToken)
    {
        var request = new MaxioCreateSubscriptionRequest { Subscription = subscription };
        var envelope = await PostAsync<MaxioCreateSubscriptionRequest, MaxioSubscriptionEnvelope>(
            "subscriptions.json", request, cancellationToken);
        return envelope.Subscription ?? throw new MaxioApiException(HttpStatusCode.UnprocessableEntity,
            "Maxio returned an empty subscription payload.");
    }

    public async Task<MaxioSubscription?> GetSubscriptionAsync(long subscriptionId, CancellationToken cancellationToken)
    {
        var envelope = await GetOrNullAsync<MaxioSubscriptionEnvelope>(
            $"subscriptions/{subscriptionId}.json", cancellationToken);
        return envelope?.Subscription;
    }

    private async Task<List<T>> GetPagedAsync<T>(string path, CancellationToken cancellationToken)
    {
        var results = new List<T>();

        for (var page = 1; page <= 100; page++)
        {
            var separator = path.Contains('?', StringComparison.Ordinal) ? "&" : "?";
            var batch = await GetAsync<List<T>>(
                $"{path}{separator}per_page={PageSize}&page={page}", cancellationToken);

            if (batch is null || batch.Count == 0)
            {
                break;
            }

            results.AddRange(batch);

            if (batch.Count < PageSize)
            {
                break;
            }
        }

        return results;
    }

    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await SendAsync(request, allowNotFound: false, cancellationToken);
        return await DeserializeAsync<T>(response, cancellationToken);
    }

    private async Task<T?> GetOrNullAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await SendAsync(request, allowNotFound: true, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        return await DeserializeAsync<T>(response, cancellationToken);
    }

    private async Task<TResponse> PostAsync<TRequest, TResponse>(string path, TRequest body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(body, options: JsonOptions)
        };
        using var response = await SendAsync(request, allowNotFound: false, cancellationToken);
        return await DeserializeAsync<TResponse>(response, cancellationToken) ??
               throw new MaxioApiException(HttpStatusCode.UnprocessableEntity,
                   "Maxio returned an empty response payload.");
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, bool allowNotFound, CancellationToken cancellationToken)
    {
        var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
        {
            return response;
        }

        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var statusCode = response.StatusCode;
        _logger.LogWarning(
            "Maxio API request {Method} {Path} failed with {StatusCode}: {ResponseBody}",
            request.Method, request.RequestUri?.PathAndQuery, (int)statusCode, body);
        response.Dispose();
        throw new MaxioApiException(statusCode, body);
    }

    private static async Task<T?> DeserializeAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken);
    }
}
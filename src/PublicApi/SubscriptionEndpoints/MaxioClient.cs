using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class MaxioClient : IMaxioClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _httpClient = httpClient;
        _options = options;
        _logger = logger;
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsForFamilyAsync(string productFamilyHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(productFamilyHandle))
        {
            throw new MaxioConfigurationException("Maxio:ProductFamilyHandle is not configured.");
        }

        const int pageSize = 200;
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var path = $"product_families/{Uri.EscapeDataString($"handle:{productFamilyHandle.Trim()}")}/products.json?page={page}&per_page={pageSize}";
            var (statusCode, body) = await SendForBodyAsync(HttpMethod.Get, path, null, cancellationToken);
            EnsureSuccess(statusCode, body, "List products for product family");

            var envelopes = Deserialize<List<MaxioProductEnvelope>>(body, statusCode);
            var batch = envelopes
                .Where(envelope => envelope.Product != null)
                .Select(envelope => envelope.Product!)
                .ToList();

            products.AddRange(batch);
            if (batch.Count < pageSize)
            {
                break;
            }
        }

        return products;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var (statusCode, body) = await SendForBodyAsync(HttpMethod.Get, path, null, cancellationToken);
        if (statusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        EnsureSuccess(statusCode, body, "Read customer by reference");
        return Deserialize<MaxioCustomerEnvelope>(body, statusCode)?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerInput customer, CancellationToken cancellationToken = default)
    {
        var request = new MaxioCreateCustomerRequest { Customer = customer };
        var (statusCode, body) = await SendForBodyAsync(HttpMethod.Post, "customers.json", request, cancellationToken);
        EnsureSuccess(statusCode, body, "Create customer");

        var envelope = Deserialize<MaxioCustomerEnvelope>(body, statusCode);
        if (envelope?.Customer == null)
        {
            throw new MaxioApiException(502, new[] { "Maxio returned an empty customer response." }, body, "Create customer");
        }

        return envelope.Customer;
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var (statusCode, body) = await SendForBodyAsync(HttpMethod.Get, path, null, cancellationToken);
        if (statusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        EnsureSuccess(statusCode, body, "Find subscription by reference");
        return Deserialize<MaxioSubscriptionEnvelope>(body, statusCode)?.Subscription;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscriptionInput subscription, CancellationToken cancellationToken = default)
    {
        var request = new MaxioCreateSubscriptionRequest { Subscription = subscription };
        var (statusCode, body) = await SendForBodyAsync(HttpMethod.Post, "subscriptions.json", request, cancellationToken);
        EnsureSuccess(statusCode, body, "Create subscription");

        var envelope = Deserialize<MaxioSubscriptionEnvelope>(body, statusCode);
        if (envelope?.Subscription == null)
        {
            throw new MaxioApiException(502, new[] { "Maxio returned an empty subscription response." }, body, "Create subscription");
        }

        return envelope.Subscription;
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default)
    {
        var path = $"customers/{customerId}/subscriptions.json";
        var (statusCode, body) = await SendForBodyAsync(HttpMethod.Get, path, null, cancellationToken);
        EnsureSuccess(statusCode, body, "List customer subscriptions");

        var envelopes = Deserialize<List<MaxioSubscriptionEnvelope>>(body, statusCode);
        return envelopes
            .Where(envelope => envelope.Subscription != null)
            .Select(envelope => envelope.Subscription!)
            .ToList();
    }

    private async Task<(HttpStatusCode StatusCode, string Body)> SendForBodyAsync(
        HttpMethod method,
        string relativePath,
        object? body,
        CancellationToken cancellationToken)
    {
        var baseUrl = ResolveBaseUrl();
        var apiKey = _options.Value.ApiKey;
        var url = $"{baseUrl}/{relativePath.TrimStart('/')}";

        using var request = new HttpRequestMessage(method, url);
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{apiKey}:x"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (body != null)
        {
            var json = JsonSerializer.Serialize(body, JsonOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        _logger.LogInformation("Calling Maxio {Method} {Path}", method, relativePath);

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        _logger.LogInformation(
            "Maxio {Method} {Path} responded with {StatusCode}",
            method,
            relativePath,
            (int)response.StatusCode);

        return (response.StatusCode, responseBody);
    }

    private string ResolveBaseUrl()
    {
        var options = _options.Value;

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new MaxioConfigurationException(
                "Maxio:ApiKey is not configured. Provide it via user-secrets or the MAXIO_API_KEY environment variable.");
        }

        if (!string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            return options.BaseUrl.Trim().TrimEnd('/');
        }

        if (string.IsNullOrWhiteSpace(options.Subdomain))
        {
            throw new MaxioConfigurationException(
                "Maxio:Subdomain is not configured. Provide it via user-secrets or the MAXIO_SITE_SUBDOMAIN environment variable, or set Maxio:BaseUrl.");
        }

        return $"https://{options.Subdomain.Trim()}.chargify.com";
    }

    private static void EnsureSuccess(HttpStatusCode statusCode, string body, string operation)
    {
        if ((int)statusCode >= 200 && (int)statusCode < 300)
        {
            return;
        }

        var errors = MaxioErrorParser.Parse(body);
        if (errors.Count == 0)
        {
            errors = new[] { $"Maxio returned HTTP {(int)statusCode} ({statusCode})." };
        }

        throw new MaxioApiException((int)statusCode, errors, body, operation);
    }

    private static T Deserialize<T>(string body, HttpStatusCode statusCode)
    {
        try
        {
            var result = JsonSerializer.Deserialize<T>(body, JsonOptions);
            if (result == null)
            {
                throw new MaxioApiException(
                    (int)statusCode,
                    new[] { "Maxio returned an empty response body." },
                    body,
                    "Deserialize Maxio response");
            }

            return result;
        }
        catch (JsonException exception)
        {
            throw new MaxioApiException(
                502,
                new[] { $"Maxio returned an invalid JSON response: {exception.Message}" },
                body,
                "Deserialize Maxio response");
        }
    }
}

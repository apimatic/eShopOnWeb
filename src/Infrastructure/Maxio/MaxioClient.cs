using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using Microsoft.eShopWeb.Infrastructure.Maxio.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

internal class MaxioClient : IMaxioClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString
    };

    private readonly HttpClient _httpClient;
    private readonly IOptions<MaxioSettings> _settings;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient httpClient, IOptions<MaxioSettings> settings, ILogger<MaxioClient> logger)
    {
        _httpClient = httpClient;
        _settings = settings;
        _logger = logger;
    }

    public async Task<IReadOnlyList<MaxioProduct>> GetProductsForFamilyAsync(string productFamilyHandle, CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();
        const int perPage = 200;

        for (var page = 1; page <= 100; page++)
        {
            var path = $"product_families/{Uri.EscapeDataString("handle:" + productFamilyHandle)}/products.json";
            var query = new Dictionary<string, string?>
            {
                ["page"] = page.ToString(),
                ["per_page"] = perPage.ToString()
            };

            var batch = await SendAsync<List<MaxioProductResponse>>(HttpMethod.Get, path, query, null, true, cancellationToken)
                ?? new List<MaxioProductResponse>();

            foreach (var item in batch)
            {
                if (item.Product is not null)
                {
                    products.Add(item.Product);
                }
            }

            if (batch.Count < perPage)
            {
                break;
            }
        }

        return products;
    }

    public async Task<MaxioProduct?> GetProductByHandleAsync(string handle, CancellationToken cancellationToken)
    {
        var path = $"products/handle/{Uri.EscapeDataString(handle)}.json";
        var response = await SendAsync<MaxioProductResponse>(HttpMethod.Get, path, null, null, true, cancellationToken);
        return response?.Product;
    }

    public async Task<MaxioCustomer?> LookupCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = "customers/lookup.json";
        var query = new Dictionary<string, string?> { ["reference"] = reference };
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Get, path, query, null, true, cancellationToken);
        return response?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken)
    {
        var body = new MaxioCreateCustomerRequest { Customer = customer };
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Post, "customers.json", null, body, false, cancellationToken);
        return response?.Customer ?? throw new MaxioApiException(502, "Maxio returned an empty customer response.");
    }

    public async Task<MaxioSubscription?> LookupSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = "subscriptions/lookup.json";
        var query = new Dictionary<string, string?> { ["reference"] = reference };
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Get, path, query, null, true, cancellationToken);
        return response?.Subscription;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscription subscription, CancellationToken cancellationToken)
    {
        var body = new MaxioCreateSubscriptionRequest { Subscription = subscription };
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Post, "subscriptions.json", null, body, false, cancellationToken);
        return response?.Subscription ?? throw new MaxioApiException(502, "Maxio returned an empty subscription response.");
    }

    public async Task<MaxioSubscription?> GetSubscriptionAsync(int subscriptionId, CancellationToken cancellationToken)
    {
        var path = $"subscriptions/{subscriptionId}.json";
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Get, path, null, null, true, cancellationToken);
        return response?.Subscription;
    }

    public async Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        var path = $"customers/{customerId}/subscriptions.json";
        var response = await SendAsync<List<MaxioSubscriptionResponse>>(HttpMethod.Get, path, null, null, true, cancellationToken)
            ?? new List<MaxioSubscriptionResponse>();

        var subscriptions = new List<MaxioSubscription>();
        foreach (var item in response)
        {
            if (item.Subscription is not null)
            {
                subscriptions.Add(item.Subscription);
            }
        }

        return subscriptions;
    }

    private async Task<T?> SendAsync<T>(
        HttpMethod method,
        string relativePath,
        IReadOnlyDictionary<string, string?>? query,
        object? body,
        bool allowNotFound,
        CancellationToken cancellationToken)
    {
        var requestUri = BuildUri(relativePath, query);
        using var request = new HttpRequestMessage(method, requestUri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = BuildAuthorizationHeader();

        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body, JsonOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogError(ex, "Maxio request failed: {Method} {Path}", method, relativePath);
            throw new MaxioApiException(0, $"Unable to reach Maxio: {ex.Message}", innerException: ex);
        }

        using (response)
        {
            var content = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                if (string.IsNullOrWhiteSpace(content))
                {
                    return default;
                }

                try
                {
                    return JsonSerializer.Deserialize<T>(content, JsonOptions);
                }
                catch (JsonException ex)
                {
                    _logger.LogError(ex, "Failed to deserialize Maxio response for {Method} {Path}", method, relativePath);
                    throw new MaxioApiException((int)response.StatusCode, "Maxio returned an invalid response.", innerException: ex);
                }
            }

            if (response.StatusCode == System.Net.HttpStatusCode.NotFound && allowNotFound)
            {
                return default;
            }

            var errors = ExtractErrors(content);
            var message = errors.Count > 0
                ? string.Join("; ", errors)
                : $"Maxio request failed with status {(int)response.StatusCode}.";

            _logger.LogWarning(
                "Maxio request failed: {Method} {Path} returned {StatusCode}. Errors: {Errors}",
                method,
                relativePath,
                (int)response.StatusCode,
                message);

            throw new MaxioApiException((int)response.StatusCode, message, errors);
        }
    }

    private Uri BuildUri(string relativePath, IReadOnlyDictionary<string, string?>? query)
    {
        var baseUrl = ResolveBaseUrl();
        var builder = new StringBuilder(baseUrl);
        builder.Append(relativePath.TrimStart('/'));

        if (query is not null && query.Count > 0)
        {
            var first = true;
            foreach (var pair in query)
            {
                if (pair.Value is null)
                {
                    continue;
                }

                builder.Append(first ? '?' : '&');
                builder.Append(Uri.EscapeDataString(pair.Key));
                builder.Append('=');
                builder.Append(Uri.EscapeDataString(pair.Value));
                first = false;
            }
        }

        return new Uri(builder.ToString(), UriKind.Absolute);
    }

    private string ResolveBaseUrl()
    {
        var settings = _settings.Value;

        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            var overrideUrl = settings.BaseUrl.Trim();
            return overrideUrl.EndsWith('/') ? overrideUrl : overrideUrl + "/";
        }

        if (string.IsNullOrWhiteSpace(settings.Subdomain))
        {
            throw new MaxioConfigurationException("Maxio:Subdomain or Maxio:BaseUrl must be configured.");
        }

        var subdomain = settings.Subdomain.Trim().Trim('/');
        return $"https://{subdomain}.chargify.com/";
    }

    private AuthenticationHeaderValue BuildAuthorizationHeader()
    {
        var apiKey = _settings.Value.ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new MaxioConfigurationException("Maxio:ApiKey must be configured.");
        }

        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{apiKey.Trim()}:x"));
        return new AuthenticationHeaderValue("Basic", credentials);
    }

    private static List<string> ExtractErrors(string content)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(content))
        {
            return errors;
        }

        try
        {
            var node = JsonNode.Parse(content);
            if (node is null)
            {
                return errors;
            }

            if (node is JsonObject obj)
            {
                if (obj.TryGetPropertyValue("error", out var errorNode) && errorNode is not null)
                {
                    CollectStrings(errorNode, errors);
                }

                if (obj.TryGetPropertyValue("errors", out var errorsNode) && errorsNode is not null)
                {
                    CollectStrings(errorsNode, errors);
                }
            }
            else
            {
                CollectStrings(node, errors);
            }
        }
        catch (JsonException)
        {
            errors.Add(content.Trim());
        }

        return errors;
    }

    private static void CollectStrings(JsonNode node, List<string> errors)
    {
        switch (node)
        {
            case JsonValue value:
                var text = value.ToString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    errors.Add(text);
                }
                break;
            case JsonArray array:
                foreach (var child in array)
                {
                    if (child is not null)
                    {
                        CollectStrings(child, errors);
                    }
                }
                break;
            case JsonObject obj:
                foreach (var pair in obj)
                {
                    if (pair.Value is not null)
                    {
                        CollectStrings(pair.Value, errors);
                    }
                }
                break;
        }
    }
}

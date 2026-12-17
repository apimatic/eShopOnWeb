using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public class MaxioClient : IMaxioClient
{
    private const int PageSize = 200;

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(
        HttpClient httpClient,
        IOptions<MaxioOptions> options,
        ILogger<MaxioClient> logger)
    {
        _httpClient = httpClient;
        _options = options;
        _logger = logger;
    }

    public async Task<IReadOnlyList<MaxioProduct>> GetProductsForFamilyAsync(
        string productFamilyHandle,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(productFamilyHandle))
        {
            throw new MaxioConfigurationException("Maxio:ProductFamilyHandle is not configured.");
        }

        var products = new List<MaxioProduct>();
        var page = 1;

        while (true)
        {
            var path = $"product_families/handle:{Uri.EscapeDataString(productFamilyHandle)}/products.json?per_page={PageSize}&page={page}";
            var envelopes = await SendAsync<List<MaxioProductEnvelope>>(
                HttpMethod.Get, path, null, cancellationToken);

            if (envelopes is null || envelopes.Count == 0)
            {
                break;
            }

            products.AddRange(envelopes
                .Where(envelope => envelope.Product is not null)
                .Select(envelope => envelope.Product!));

            if (envelopes.Count < PageSize)
            {
                break;
            }

            page++;
        }

        return products;
    }

    public async Task<MaxioProduct?> GetProductByHandleAsync(
        string productHandle,
        CancellationToken cancellationToken = default)
    {
        var path = $"products/handle/{Uri.EscapeDataString(productHandle)}.json";
        var envelope = await SendAsync<MaxioProductEnvelope>(
            HttpMethod.Get, path, null, cancellationToken, allowNotFound: true);

        return envelope?.Product;
    }

    public async Task<MaxioCustomer?> LookupCustomerByReferenceAsync(
        string reference,
        CancellationToken cancellationToken = default)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var envelope = await SendAsync<MaxioCustomerEnvelope>(
            HttpMethod.Get, path, null, cancellationToken, allowNotFound: true);

        return envelope?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(
        MaxioCreateCustomer customer,
        string uniquenessToken,
        CancellationToken cancellationToken = default)
    {
        var request = new MaxioCreateCustomerRequest
        {
            Customer = customer,
            UniquenessToken = uniquenessToken
        };

        var envelope = await SendAsync<MaxioCustomerEnvelope>(
            HttpMethod.Post, "customers.json", request, cancellationToken);

        if (envelope?.Customer is null)
        {
            throw new MaxioApiException(
                HttpStatusCode.BadGateway,
                new[] { "Maxio returned an empty customer response." });
        }

        return envelope.Customer;
    }

    public async Task<MaxioSubscription?> LookupSubscriptionByReferenceAsync(
        string reference,
        CancellationToken cancellationToken = default)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var envelope = await SendAsync<MaxioSubscriptionEnvelope>(
            HttpMethod.Get, path, null, cancellationToken, allowNotFound: true);

        return envelope?.Subscription;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        MaxioCreateSubscription subscription,
        string uniquenessToken,
        CancellationToken cancellationToken = default)
    {
        var request = new MaxioCreateSubscriptionRequest
        {
            Subscription = subscription,
            UniquenessToken = uniquenessToken
        };

        var envelope = await SendAsync<MaxioSubscriptionEnvelope>(
            HttpMethod.Post, "subscriptions.json", request, cancellationToken);

        if (envelope?.Subscription is null)
        {
            throw new MaxioApiException(
                HttpStatusCode.BadGateway,
                new[] { "Maxio returned an empty subscription response." });
        }

        return envelope.Subscription;
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(
        int customerId,
        CancellationToken cancellationToken = default)
    {
        var path = $"customers/{customerId}/subscriptions.json";
        var envelopes = await SendAsync<List<MaxioSubscriptionEnvelope>>(
            HttpMethod.Get, path, null, cancellationToken);

        return envelopes?
            .Where(envelope => envelope.Subscription is not null)
            .Select(envelope => envelope.Subscription!)
            .ToList() ?? new List<MaxioSubscription>();
    }

    private async Task<T?> SendAsync<T>(
        HttpMethod method,
        string relativePath,
        object? body,
        CancellationToken cancellationToken,
        bool allowNotFound = false)
    {
        var options = _options.Value;
        options.EnsureApiKeyConfigured();
        var baseUrl = options.ResolveBaseUrl();
        var uri = new Uri($"{baseUrl}/{relativePath.TrimStart('/')}");

        using var request = new HttpRequestMessage(method, uri);
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{options.ApiKey}:x"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (body is not null)
        {
            request.Content = new StringContent(
                JsonSerializer.Serialize(body, SerializerOptions),
                Encoding.UTF8,
                "application/json");
        }

        _logger.LogDebug("Calling Maxio {Method} {Path}", method.Method, relativePath);

        using var response = await _httpClient.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        _logger.LogDebug(
            "Maxio {Method} {Path} responded with {StatusCode}",
            method.Method,
            relativePath,
            (int)response.StatusCode);

        if (response.StatusCode == HttpStatusCode.NotFound && allowNotFound)
        {
            return default;
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var errors = ParseErrors(content, response);
            throw new MaxioApiException(response.StatusCode, errors, content);
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            return default;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(content, SerializerOptions);
        }
        catch (JsonException ex)
        {
            throw new MaxioApiException(
                HttpStatusCode.BadGateway,
                new[] { $"Maxio returned an unexpected response shape: {ex.Message}" },
                content);
        }
    }

    private static IReadOnlyList<string> ParseErrors(string? content, HttpResponseMessage response)
    {
        var errors = new List<string>();

        if (!string.IsNullOrWhiteSpace(content))
        {
            try
            {
                using var document = JsonDocument.Parse(content);
                if (document.RootElement.TryGetProperty("errors", out var errorElement))
                {
                    CollectErrors(errorElement, errors);
                }
            }
            catch (JsonException)
            {
                // Fall back to the raw response body below.
            }
        }

        if (errors.Count == 0)
        {
            errors.Add(string.IsNullOrWhiteSpace(content)
                ? response.ReasonPhrase ?? "Maxio API request failed."
                : content!);
        }

        return errors;
    }

    private static void CollectErrors(JsonElement element, List<string> errors)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                var value = element.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    errors.Add(value!);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    CollectErrors(item, errors);
                }
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in property.Value.EnumerateArray())
                        {
                            errors.Add($"{property.Name}: {item}");
                        }
                    }
                    else if (property.Value.ValueKind == JsonValueKind.String)
                    {
                        errors.Add($"{property.Name}: {property.Value.GetString()}");
                    }
                    else
                    {
                        CollectErrors(property.Value, errors);
                    }
                }
                break;
            case JsonValueKind.Null:
                break;
            default:
                errors.Add(element.ToString());
                break;
        }
    }
}

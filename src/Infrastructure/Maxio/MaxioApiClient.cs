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
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Thin HTTP client over the Maxio Advanced Billing OpenAPI contract in maxio-spec/.
/// Authentication is HTTP Basic with the API key as username and "x" as password.
/// </summary>
public sealed class MaxioApiClient
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioApiClient> _logger;

    public MaxioApiClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioApiClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    internal async Task<IReadOnlyList<MaxioProduct>> ListProductsForFamilyAsync(string productFamilyHandle, CancellationToken cancellationToken)
    {
        EnsureAuthenticationConfigured();
        var handle = productFamilyHandle.Trim();
        if (handle.StartsWith("handle:", StringComparison.OrdinalIgnoreCase))
        {
            handle = handle["handle:".Length..];
        }

        const int perPage = 200;
        var results = new List<MaxioProduct>();
        for (var page = 1; page <= 100; page++)
        {
            var path = $"product_families/handle:{Uri.EscapeDataString(handle)}/products.json?per_page={perPage}&page={page}";
            var envelopes = await SendAsync<List<MaxioProductEnvelope>>(HttpMethod.Get, path, null, cancellationToken)
                ?? new List<MaxioProductEnvelope>();
            var products = envelopes.Where(e => e.Product is not null).Select(e => e.Product!).ToList();
            results.AddRange(products);
            if (products.Count < perPage)
            {
                break;
            }
        }

        return results;
    }

    internal async Task<MaxioCustomer?> GetCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        EnsureAuthenticationConfigured();
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var envelope = await SendAsync<MaxioCustomerEnvelope>(HttpMethod.Get, path, null, cancellationToken, treatNotFoundAsNull: true);
        return envelope?.Customer;
    }

    internal async Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerInput input, CancellationToken cancellationToken)
    {
        EnsureAuthenticationConfigured();
        var request = new MaxioCreateCustomerRequest { Customer = input };
        var envelope = await SendAsync<MaxioCustomerEnvelope>(HttpMethod.Post, "customers.json", request, cancellationToken);
        return envelope?.Customer
            ?? throw new BillingException(BillingErrorType.Upstream, "Maxio returned an empty customer response.");
    }

    internal async Task<MaxioSubscription?> GetSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        EnsureAuthenticationConfigured();
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var envelope = await SendAsync<MaxioSubscriptionEnvelope>(HttpMethod.Get, path, null, cancellationToken, treatNotFoundAsNull: true);
        return envelope?.Subscription;
    }

    internal async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        EnsureAuthenticationConfigured();
        var path = $"customers/{customerId}/subscriptions.json";
        var envelopes = await SendAsync<List<MaxioSubscriptionEnvelope>>(HttpMethod.Get, path, null, cancellationToken)
            ?? new List<MaxioSubscriptionEnvelope>();
        return envelopes.Where(e => e.Subscription is not null).Select(e => e.Subscription!).ToList();
    }

    internal async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionInput input, CancellationToken cancellationToken)
    {
        EnsureAuthenticationConfigured();
        var request = new MaxioCreateSubscriptionRequest { Subscription = input };
        var envelope = await SendAsync<MaxioSubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", request, cancellationToken);
        return envelope?.Subscription
            ?? throw new BillingException(BillingErrorType.Upstream, "Maxio returned an empty subscription response.");
    }

    private void EnsureAuthenticationConfigured()
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new BillingException(BillingErrorType.Configuration, "Maxio:ApiKey is not configured.");
        }

        _ = _options.ResolveBaseUrl();
    }

    private async Task<T?> SendAsync<T>(
        HttpMethod method,
        string relativePath,
        object? body,
        CancellationToken cancellationToken,
        bool treatNotFoundAsNull = false)
    {
        var baseUrl = _options.ResolveBaseUrl();
        var requestUri = new Uri($"{baseUrl}/{relativePath.TrimStart('/')}");
        using var request = new HttpRequestMessage(method, requestUri);
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body, SerializerOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound && treatNotFoundAsNull)
        {
            return default;
        }

        if (!response.IsSuccessStatusCode)
        {
            var errors = ParseErrors(responseBody);
            var status = (int)response.StatusCode;
            var errorType = response.StatusCode switch
            {
                HttpStatusCode.NotFound => BillingErrorType.NotFound,
                HttpStatusCode.UnprocessableEntity => BillingErrorType.Unprocessable,
                _ => BillingErrorType.Upstream
            };
            var message = errors.Count > 0
                ? $"Maxio API request {method} {relativePath} failed ({status}): {string.Join("; ", errors)}"
                : $"Maxio API request {method} {relativePath} failed ({status}).";

            _logger.LogWarning("Maxio API request {Method} {Path} failed with status {StatusCode}: {Errors}",
                method, relativePath, status, string.Join("; ", errors));

            throw new BillingException(errorType, message, status);
        }

        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return default;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(responseBody, SerializerOptions);
        }
        catch (JsonException ex)
        {
            throw new BillingException(
                BillingErrorType.Upstream,
                $"Maxio API request {method} {relativePath} returned an invalid JSON response.",
                ex);
        }
    }

    private static List<string> ParseErrors(string body)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(body))
        {
            return errors;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            ExtractErrors(document.RootElement, errors);
        }
        catch (JsonException)
        {
            errors.Add(body.Trim());
        }

        return errors;
    }

    private static void ExtractErrors(JsonElement element, List<string> errors)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                var text = element.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    errors.Add(text);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    ExtractErrors(item, errors);
                }
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.NameEquals("errors") || property.NameEquals("error") || property.NameEquals("customer"))
                    {
                        ExtractErrors(property.Value, errors);
                    }
                    else if (property.Value.ValueKind == JsonValueKind.String)
                    {
                        var value = property.Value.GetString();
                        if (!string.IsNullOrWhiteSpace(value))
                        {
                            errors.Add($"{property.Name}: {value}");
                        }
                    }
                    else if (property.Value.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
                    {
                        var before = errors.Count;
                        ExtractErrors(property.Value, errors);
                        if (errors.Count > before && property.Name is not ("errors" or "error" or "customer"))
                        {
                            for (var i = before; i < errors.Count; i++)
                            {
                                errors[i] = $"{property.Name}: {errors[i]}";
                            }
                        }
                    }
                }
                break;
        }
    }
}

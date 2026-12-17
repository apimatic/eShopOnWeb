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
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioBillingClient : IMaxioBillingClient
{
    private const int MaxPageSize = 200;
    private const int MaxPages = 100;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;

    public MaxioBillingClient(HttpClient httpClient, IOptions<MaxioSettings> settings)
    {
        var value = settings.Value;
        if (string.IsNullOrWhiteSpace(value.ApiKey))
        {
            throw new InvalidOperationException("Maxio:ApiKey is not configured.");
        }

        var baseUrl = ResolveBaseUrl(value);
        httpClient.BaseAddress = new Uri(baseUrl, UriKind.Absolute);
        httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{value.ApiKey}:x")));
        httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        _httpClient = httpClient;
    }

    public static string ResolveBaseUrl(MaxioSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            var configured = settings.BaseUrl.Trim();
            return configured.EndsWith("/", StringComparison.Ordinal) ? configured : configured + "/";
        }

        if (string.IsNullOrWhiteSpace(settings.Subdomain))
        {
            throw new InvalidOperationException("Maxio:Subdomain is not configured and Maxio:BaseUrl is not set.");
        }

        return $"https://{settings.Subdomain}.chargify.com/";
    }

    public async Task<IReadOnlyList<MaxioProductFamily>> ListProductFamiliesAsync(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "product_families.json");
        var envelopes = await SendAsync<List<MaxioProductFamilyResponse>>(request, cancellationToken) ?? new List<MaxioProductFamilyResponse>();
        return envelopes
            .Where(item => item.ProductFamily != null)
            .Select(item => item.ProductFamily!)
            .ToList();
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();
        for (var page = 1; page <= MaxPages; page++)
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"products.json?page={page}&per_page={MaxPageSize}");
            var envelopes = await SendAsync<List<MaxioProductResponse>>(request, cancellationToken) ?? new List<MaxioProductResponse>();
            products.AddRange(envelopes
                .Where(item => item.Product != null)
                .Select(item => item.Product!));

            if (envelopes.Count < MaxPageSize)
            {
                break;
            }
        }

        return products;
    }

    public async Task<MaxioCustomer?> LookupCustomerByReferenceAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        var escaped = Uri.EscapeDataString(reference);
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"customers/lookup.json?reference={escaped}");
        var envelope = await SendAsync<MaxioCustomerResponse>(
            request,
            cancellationToken,
            allowNotFound: true);
        return envelope?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(
        MaxioCreateCustomer customer,
        CancellationToken cancellationToken)
    {
        var payload = new MaxioCreateCustomerRequest { Customer = customer };
        using var request = CreateJsonRequest(HttpMethod.Post, "customers.json", payload);
        var envelope = await SendAsync<MaxioCustomerResponse>(request, cancellationToken);
        return envelope?.Customer
            ?? throw new InvalidOperationException("Maxio returned an empty customer response.");
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        var escaped = Uri.EscapeDataString(reference);
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"subscriptions/lookup.json?reference={escaped}");
        var envelope = await SendAsync<MaxioSubscriptionResponse>(
            request,
            cancellationToken,
            allowNotFound: true);
        return envelope?.Subscription;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        MaxioCreateSubscription subscription,
        CancellationToken cancellationToken)
    {
        var payload = new MaxioCreateSubscriptionRequest { Subscription = subscription };
        using var request = CreateJsonRequest(HttpMethod.Post, "subscriptions.json", payload);
        var envelope = await SendAsync<MaxioSubscriptionResponse>(request, cancellationToken);
        return envelope?.Subscription
            ?? throw new InvalidOperationException("Maxio returned an empty subscription response.");
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListSubscriptionsByCustomerAsync(
        int customerId,
        CancellationToken cancellationToken)
    {
        var subscriptions = new List<MaxioSubscription>();
        for (var page = 1; page <= MaxPages; page++)
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"subscriptions.json?customer_id={customerId}&page={page}&per_page={MaxPageSize}");
            var envelopes = await SendAsync<List<MaxioSubscriptionResponse>>(request, cancellationToken) ?? new List<MaxioSubscriptionResponse>();
            subscriptions.AddRange(envelopes
                .Where(item => item.Subscription != null)
                .Select(item => item.Subscription!));

            if (envelopes.Count < MaxPageSize)
            {
                break;
            }
        }

        return subscriptions;
    }

    private static HttpRequestMessage CreateJsonRequest(HttpMethod method, string relativeUri, object payload)
    {
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        return new HttpRequestMessage(method, relativeUri)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private async Task<T?> SendAsync<T>(
        HttpRequestMessage request,
        CancellationToken cancellationToken,
        bool allowNotFound = false)
    {
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
        {
            return default;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw BuildException(response, body);
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            return default;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(body, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new MaxioApiException(
                (int)response.StatusCode,
                body,
                Array.Empty<string>(),
                $"Maxio returned an unreadable response: {ex.Message}");
        }
    }

    private static MaxioApiException BuildException(HttpResponseMessage response, string body)
    {
        var errors = ParseErrors(body);
        var statusCode = (int)response.StatusCode;
        var message = errors.Count > 0
            ? $"Maxio request failed with status {statusCode}: {string.Join("; ", errors)}"
            : $"Maxio request failed with status {statusCode} ({response.ReasonPhrase}).";

        return new MaxioApiException(statusCode, body, errors, message);
    }

    private static IReadOnlyList<string> ParseErrors(string body)
    {
        var messages = new List<string>();
        if (string.IsNullOrWhiteSpace(body))
        {
            return messages;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return messages;
            }

            if (root.TryGetProperty("errors", out var errors))
            {
                CollectErrorValues(errors, messages);
            }

            if (root.TryGetProperty("error", out var error))
            {
                CollectErrorValues(error, messages);
            }
        }
        catch (JsonException)
        {
            var trimmed = body.Trim();
            if (trimmed.Length > 0 && trimmed.Length <= 500)
            {
                messages.Add(trimmed);
            }
        }

        return messages;
    }

    private static void CollectErrorValues(JsonElement element, List<string> messages)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                var value = element.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    messages.Add(value);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    CollectErrorValues(item, messages);
                }
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.String)
                    {
                        var message = property.Value.GetString();
                        if (!string.IsNullOrWhiteSpace(message))
                        {
                            messages.Add($"{property.Name}: {message}");
                        }
                    }
                    else
                    {
                        CollectErrorValues(property.Value, messages);
                    }
                }
                break;
        }
    }
}

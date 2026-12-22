using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// HTTP client for the Maxio Advanced Billing REST API (Chargify-compatible JSON contract).
/// Authentication is HTTP Basic with the site API key as the user name and an empty password.
/// </summary>
public class MaxioBillingClient : IMaxioBillingClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        // Maxio's JSON contract is snake_case (price_in_cents, first_name, ...).
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
    };

    // Maxio handles are slug-like; validating instead of percent-encoding keeps the
    // "handle:<handle>" path segments on the wire exactly as Maxio routes them.
    private static readonly System.Text.RegularExpressions.Regex ValidHandle =
        new("^[A-Za-z0-9_-]{1,128}$", System.Text.RegularExpressions.RegexOptions.Compiled);

    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioBillingClient> _logger;

    public MaxioBillingClient(HttpClient httpClient, IOptions<MaxioSettings> settings, ILogger<MaxioBillingClient> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        var options = settings?.Value ?? throw new ArgumentNullException(nameof(settings));

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new MaxioNotConfiguredException(
                $"{MaxioSettings.ConfigSectionName}:ApiKey must be configured to call the Maxio API.");
        }

        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _httpClient.BaseAddress = new Uri(options.ResolveBaseUrl());
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes(options.ApiKey + ":"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task<MaxioSiteInfo> GetSiteInfoAsync(CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(() => _httpClient.GetAsync("site.json", cancellationToken), cancellationToken);
        var site = Deserialize<SiteEnvelope>(await ReadBodyAsync(response, cancellationToken), cancellationToken)?.Site;
        return site ?? new MaxioSiteInfo();
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductFamilyProductsAsync(string productFamilyHandle, CancellationToken cancellationToken = default)
    {
        var path = $"product_families/handle:{RequireValidHandle(productFamilyHandle, nameof(productFamilyHandle))}/products.json";
        using var response = await SendAsync(() => _httpClient.GetAsync(path, cancellationToken), cancellationToken);
        var envelopes = Deserialize<List<ProductEnvelope>>(await ReadBodyAsync(response, cancellationToken), cancellationToken);
        var products = new List<MaxioProduct>();
        if (envelopes != null)
        {
            foreach (var envelope in envelopes)
            {
                if (envelope.Product != null)
                {
                    products.Add(envelope.Product);
                }
            }
        }

        return products;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var path = $"customers.json?reference={Uri.EscapeDataString(reference)}";
        HttpResponseMessage response;
        try
        {
            response = await SendAsync(() => _httpClient.GetAsync(path, cancellationToken), cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 404)
        {
            // Maxio answers 404 (not an empty list) when no customer carries this reference.
            return null;
        }

        using (response)
        {
            // Maxio answers a present reference with a single {"customer": {...}} object
            // (and 404, handled above, when no customer carries it).
            var envelope = Deserialize<CustomerEnvelope>(await ReadBodyAsync(response, cancellationToken), cancellationToken);
            return envelope?.Customer;
        }
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerDetails details, CancellationToken cancellationToken = default)
    {
        var body = new CustomerEnvelope
        {
            Customer = new MaxioCustomer
            {
                Reference = details.Reference,
                Email = details.Email,
                FirstName = details.FirstName,
                LastName = details.LastName,
                Organization = details.Organization,
            }
        };

        using var response = await SendAsync(
            () => _httpClient.PostAsync("customers.json", ToJsonContent(body), cancellationToken),
            cancellationToken);

        var envelope = Deserialize<CustomerEnvelope>(await ReadBodyAsync(response, cancellationToken), cancellationToken);
        if (envelope?.Customer == null)
        {
            throw new MaxioApiException((int)response.StatusCode, new[] { "Maxio returned an unexpected customer payload." });
        }

        return envelope.Customer;
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(
            () => _httpClient.GetAsync($"customers/{customerId}/subscriptions.json", cancellationToken),
            cancellationToken);
        var envelopes = Deserialize<List<SubscriptionEnvelope>>(await ReadBodyAsync(response, cancellationToken), cancellationToken);
        var subscriptions = new List<MaxioSubscription>();
        if (envelopes != null)
        {
            foreach (var envelope in envelopes)
            {
                if (envelope.Subscription != null)
                {
                    subscriptions.Add(envelope.Subscription);
                }
            }
        }

        return subscriptions;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionDetails details, CancellationToken cancellationToken = default)
    {
        // The create payload identifies the customer by reference and the product by handle.
        var payload = new Dictionary<string, object>
        {
            ["subscription"] = new Dictionary<string, object?>
            {
                ["customer_reference"] = details.CustomerReference,
                ["product_handle"] = details.ProductHandle,
                ["reference"] = details.Reference,
                ["payment_collection_method"] = details.PaymentCollectionMethod,
            }
        };

        using var response = await SendAsync(
            () => _httpClient.PostAsync("subscriptions.json", ToJsonContent(payload), cancellationToken),
            cancellationToken);

        var envelope = Deserialize<SubscriptionEnvelope>(await ReadBodyAsync(response, cancellationToken), cancellationToken);
        if (envelope?.Subscription == null)
        {
            throw new MaxioApiException((int)response.StatusCode, new[] { "Maxio returned an unexpected subscription payload." });
        }

        return envelope.Subscription;
    }

    private async Task<HttpResponseMessage> SendAsync(Func<Task<HttpResponseMessage>> send, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await send();
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "Network error calling the Maxio API.");
            throw new MaxioApiException(502, new[] { "Could not reach the Maxio API." });
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Timed out calling the Maxio API.");
            throw new MaxioApiException(504, new[] { "The Maxio API did not respond in time." });
        }

        if (!response.IsSuccessStatusCode)
        {
            var errors = await ReadErrorDetailsAsync(response, cancellationToken);
            _logger.LogWarning("Maxio API returned {StatusCode}: {Errors}", (int)response.StatusCode, string.Join(" ", errors));
            response.Dispose();
            throw new MaxioApiException((int)response.StatusCode, errors);
        }

        return response;
    }

    private static async Task<string> ReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    private static async Task<IReadOnlyList<string>> ReadErrorDetailsAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var raw = await response.Content.ReadAsStringAsync(cancellationToken);
        var errors = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(raw);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errorsElement))
            {
                CollectErrors(errorsElement, errors);
            }
        }
        catch (JsonException)
        {
            // Fall through to the raw body below.
        }

        if (errors.Count == 0 && !string.IsNullOrWhiteSpace(raw))
        {
            errors.Add(raw.Length > 500 ? raw.Substring(0, 500) : raw);
        }

        if (errors.Count == 0)
        {
            errors.Add($"HTTP {(int)response.StatusCode}");
        }

        return errors;
    }

    private static void CollectErrors(JsonElement element, List<string> errors)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    CollectErrors(item, errors);
                }

                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    CollectErrors(property.Value, errors);
                }

                break;
            default:
                errors.Add(element.ToString());
                break;
        }
    }

    private static StringContent ToJsonContent(object payload)
    {
        return new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json");
    }

    private static string RequireValidHandle(string handle, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(handle) || !ValidHandle.IsMatch(handle))
        {
            throw new ArgumentException($"'{parameterName}' contains characters that are not valid in a Maxio handle.", parameterName);
        }

        return handle;
    }

    private static T? Deserialize<T>(string raw, CancellationToken cancellationToken) where T : class
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(raw, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new MaxioApiException(502, new[] { $"Could not parse the Maxio API response: {ex.Message}" });
        }
    }

    private class ProductEnvelope
    {
        [JsonPropertyName("product")]
        public MaxioProduct? Product { get; set; }
    }

    private class CustomerEnvelope
    {
        [JsonPropertyName("customer")]
        public MaxioCustomer? Customer { get; set; }
    }

    private class SubscriptionEnvelope
    {
        [JsonPropertyName("subscription")]
        public MaxioSubscription? Subscription { get; set; }
    }

    private class SiteEnvelope
    {
        [JsonPropertyName("site")]
        public MaxioSiteInfo? Site { get; set; }
    }
}
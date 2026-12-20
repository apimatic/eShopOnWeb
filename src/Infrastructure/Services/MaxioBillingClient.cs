using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Services;

/// <summary>
/// HTTP client for Maxio Advanced Billing. Contract verified against the Maxio developer
/// portal (https://developers.maxio.com/llms.txt) and the live sandbox:
///   GET  /product_families/handle:{handle}/products.json
///   GET  /customers/lookup.json?reference=...
///   POST /customers.json
///   GET  /subscriptions/lookup.json?reference=...
///   POST /subscriptions.json
///   GET  /subscriptions/{id}.json
/// Mutating requests carry a top-level uniqueness_token (Maxio duplicate prevention).
/// </summary>
public sealed class MaxioBillingClient : IMaxioBillingClient
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioBillingClient> _logger;

    public MaxioBillingClient(HttpClient httpClient, ILogger<MaxioBillingClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(string productFamilyHandle, CancellationToken cancellationToken = default)
    {
        var path = $"product_families/handle%3A{Uri.EscapeDataString(productFamilyHandle)}/products.json?per_page=200";
        using var document = await SendAsync(HttpMethod.Get, path, body: null, cancellationToken, allowNotFound: false);
        if (document is null || document.RootElement.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<MaxioProduct>();
        }

        var products = new List<MaxioProduct>();
        foreach (var wrapper in document.RootElement.EnumerateArray())
        {
            if (!TryGetObject(wrapper, "product", out var product))
            {
                continue;
            }

            products.Add(new MaxioProduct(
                Id: ReadInt64(product, "id"),
                Handle: ReadString(product, "handle") ?? string.Empty,
                Name: ReadString(product, "name") ?? string.Empty,
                Description: ReadString(product, "description"),
                PriceInCents: ReadInt32(product, "price_in_cents"),
                Interval: ReadInt32(product, "interval"),
                IntervalUnit: ReadString(product, "interval_unit") ?? string.Empty,
                RequiresPaymentMethod: ReadBoolean(product, "require_credit_card"),
                ArchivedAt: ReadDate(product, "archived_at")));
        }

        return products;
    }

    public async Task<long?> FindCustomerIdByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        using var document = await SendAsync(HttpMethod.Get, path, body: null, cancellationToken, allowNotFound: true);
        if (document is null || !TryGetObject(document.RootElement, "customer", out var customer))
        {
            return null;
        }

        var id = ReadInt64(customer, "id");
        return id == 0 ? null : id;
    }

    public async Task<long> CreateCustomerAsync(string reference, string email, string firstName, string lastName,
        string uniquenessToken, CancellationToken cancellationToken = default)
    {
        var payload = new
        {
            customer = new
            {
                first_name = firstName,
                last_name = lastName,
                email,
                reference
            },
            uniqueness_token = uniquenessToken
        };

        using var document = await SendAsync(HttpMethod.Post, "customers.json", payload, cancellationToken, allowNotFound: false);
        if (document is null || !TryGetObject(document.RootElement, "customer", out var customer))
        {
            throw new MaxioApiException(HttpStatusCode.BadGateway, new[] { "Malformed customer response" }, "customers.json");
        }

        return ReadInt64(customer, "id");
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        using var document = await SendAsync(HttpMethod.Get, path, body: null, cancellationToken, allowNotFound: true);
        return document is null ? null : ParseSubscription(document.RootElement, path);
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference,
        string uniquenessToken, CancellationToken cancellationToken = default)
    {
        // The seeded plans do not require a card. Maxio still needs a collection method for a
        // nonzero balance; "remittance" (invoice) creates an active subscription with no card.
        var payload = new
        {
            subscription = new
            {
                customer_id = customerId,
                product_handle = planHandle,
                reference,
                payment_collection_method = "remittance"
            },
            uniqueness_token = uniquenessToken
        };

        using var document = await SendAsync(HttpMethod.Post, "subscriptions.json", payload, cancellationToken, allowNotFound: false);
        if (document is null)
        {
            throw new MaxioApiException(HttpStatusCode.BadGateway, new[] { "Malformed subscription response" }, "subscriptions.json");
        }

        return ParseSubscription(document.RootElement, "subscriptions.json")
            ?? throw new MaxioApiException(HttpStatusCode.BadGateway, new[] { "Malformed subscription response" }, "subscriptions.json");
    }

    public async Task<MaxioSubscription?> GetSubscriptionAsync(long subscriptionId, CancellationToken cancellationToken = default)
    {
        var path = $"subscriptions/{subscriptionId}.json";
        using var document = await SendAsync(HttpMethod.Get, path, body: null, cancellationToken, allowNotFound: true);
        return document is null ? null : ParseSubscription(document.RootElement, path);
    }

    private async Task<JsonDocument?> SendAsync(HttpMethod method, string path, object? body,
        CancellationToken cancellationToken, bool allowNotFound)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);

        if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            _logger.LogWarning("Maxio rejected a duplicate submission on {Path}", path);
            throw new MaxioDuplicateSubmissionException(path);
        }

        if (!response.IsSuccessStatusCode)
        {
            var errors = ParseErrors(content);
            _logger.LogWarning("Maxio request to {Path} failed with {StatusCode}: {Errors}", path, (int)response.StatusCode, errors);
            throw new MaxioApiException(response.StatusCode, errors, path);
        }

        return string.IsNullOrWhiteSpace(content) ? null : JsonDocument.Parse(content);
    }

    private static MaxioSubscription? ParseSubscription(JsonElement root, string path)
    {
        if (!TryGetObject(root, "subscription", out var subscription))
        {
            throw new MaxioApiException(HttpStatusCode.BadGateway, new[] { "Malformed subscription response" }, path);
        }

        var customerId = TryGetObject(subscription, "customer", out var customer) ? ReadInt64(customer, "id") : 0;
        var planHandle = TryGetObject(subscription, "product", out var product) ? ReadString(product, "handle") : null;
        var planName = TryGetObject(subscription, "product", out product) ? ReadString(product, "name") : null;
        var productPrice = TryGetObject(subscription, "product", out product) ? ReadInt32(product, "price_in_cents") : 0;
        var price = ReadInt32(subscription, "product_price_in_cents");
        if (price == 0)
        {
            price = productPrice;
        }

        return new MaxioSubscription(
            Id: ReadInt64(subscription, "id"),
            State: ReadString(subscription, "state") ?? string.Empty,
            Reference: ReadString(subscription, "reference"),
            CustomerId: customerId,
            PlanHandle: planHandle,
            PlanName: planName,
            PriceInCents: price,
            NextAssessmentAt: ReadDate(subscription, "next_assessment_at"),
            CurrentPeriodEndsAt: ReadDate(subscription, "current_period_ends_at"));
    }

    private static IReadOnlyList<string> ParseErrors(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(content);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("errors", out var errors))
            {
                if (errors.ValueKind == JsonValueKind.Array)
                {
                    return errors.EnumerateArray()
                        .Where(e => e.ValueKind == JsonValueKind.String)
                        .Select(e => e.GetString() ?? string.Empty)
                        .Where(e => e.Length > 0)
                        .ToList();
                }

                if (errors.ValueKind == JsonValueKind.String)
                {
                    return new[] { errors.GetString() ?? string.Empty };
                }
            }

            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var error) &&
                error.ValueKind == JsonValueKind.String)
            {
                return new[] { error.GetString() ?? string.Empty };
            }
        }
        catch (JsonException)
        {
            // Fall through to a bounded, non-sensitive excerpt of an unexpected response.
        }

        return new[] { content.Length > 300 ? content[..300] : content };
    }

    private static bool TryGetObject(JsonElement element, string property, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out value) &&
            value.ValueKind == JsonValueKind.Object)
        {
            return true;
        }

        value = default;
        return false;
    }

    private static string? ReadString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long ReadInt64(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var value))
        {
            return 0;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
        {
            return number;
        }

        return value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), out var parsed) ? parsed : 0;
    }

    private static int ReadInt32(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var value))
        {
            return 0;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
        {
            return number;
        }

        return value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out var parsed) ? parsed : 0;
    }

    private static bool ReadBoolean(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
        (value.ValueKind == JsonValueKind.True || value.ValueKind == JsonValueKind.False) && value.GetBoolean();

    private static DateTimeOffset? ReadDate(JsonElement element, string property)
    {
        var value = ReadString(element, property);
        return !string.IsNullOrWhiteSpace(value) &&
               DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;
    }
}

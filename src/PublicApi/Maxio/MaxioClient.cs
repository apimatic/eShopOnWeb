using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// HTTP client built directly from the Maxio Advanced Billing spec:
/// Basic auth (API key : x), JSON, <c>*.json</c> resources, and the documented error shapes.
/// </summary>
internal sealed class MaxioClient : IMaxioClient
{
    private const int PageSize = 200; // spec maximum for per_page
    private const int MaxPages = 100; // defensive bound against a misbehaving upstream

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient httpClient, ILogger<MaxioClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task<MaxioProductFamily?> FindProductFamilyByHandleAsync(string handle, CancellationToken cancellationToken)
    {
        var families = await GetAsync<List<MaxioProductFamilyEnvelope>>(
            "product_families.json", $"GET product_families.json", cancellationToken);

        return families
            .Select(f => f.ProductFamily)
            .FirstOrDefault(f => f is not null &&
                                 string.Equals(f.Handle, handle, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var path = $"products.json?page={page}&per_page={PageSize}";
            var batch = await GetAsync<List<MaxioProductEnvelope>>(path, $"GET {path}", cancellationToken);
            var pageItems = batch
                .Where(p => p.Product is not null)
                .Select(p => p.Product!)
                .ToList();

            products.AddRange(pageItems);
            if (pageItems.Count < PageSize)
            {
                break;
            }

            if (page == MaxPages)
            {
                _logger.LogWarning("Maxio product listing reached the {MaxPages} page safety limit", MaxPages);
            }
        }

        return products;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var envelope = await GetAsync<MaxioCustomerEnvelope>(
            path, $"GET customers/lookup.json", cancellationToken, notFoundReturnsNull: true);
        return envelope?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomerAttributes attributes, CancellationToken cancellationToken)
    {
        var response = await PostAsync<MaxioCustomerEnvelope>(
            "customers.json",
            new MaxioCreateCustomerRequest { Customer = attributes },
            "POST customers.json",
            cancellationToken);

        return response.Customer ?? throw new MaxioApiException(
            "POST customers.json", HttpStatusCode.OK, new[] { "Maxio returned an empty customer response" });
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var envelope = await GetAsync<MaxioSubscriptionEnvelope>(
            path, $"GET subscriptions/lookup.json", cancellationToken, notFoundReturnsNull: true);
        return envelope?.Subscription;
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var subscriptions = await GetAsync<List<MaxioSubscriptionEnvelope>>(
            $"customers/{customerId}/subscriptions.json",
            "GET customers/{id}/subscriptions.json",
            cancellationToken);

        return subscriptions
            .Where(s => s.Subscription is not null)
            .Select(s => s.Subscription!)
            .ToList();
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscriptionAttributes attributes, CancellationToken cancellationToken)
    {
        var response = await PostAsync<MaxioSubscriptionEnvelope>(
            "subscriptions.json",
            new MaxioCreateSubscriptionRequest { Subscription = attributes },
            "POST subscriptions.json",
            cancellationToken);

        return response.Subscription ?? throw new MaxioApiException(
            "POST subscriptions.json", HttpStatusCode.Created, new[] { "Maxio returned an empty subscription response" });
    }

    private async Task<T?> GetAsync<T>(string path, string operation, CancellationToken cancellationToken,
        bool notFoundReturnsNull = false)
    {
        using var response = await _httpClient.GetAsync(path, cancellationToken);
        if (notFoundReturnsNull && response.StatusCode == HttpStatusCode.NotFound)
        {
            return default;
        }

        await EnsureSuccessAsync(response, operation, cancellationToken);
        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        return Deserialize<T>(json, operation);
    }

    private async Task<T> PostAsync<T>(string path, object body, string operation, CancellationToken cancellationToken)
    {
        using var content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), System.Text.Encoding.UTF8, "application/json");
        using var response = await _httpClient.PostAsync(path, content, cancellationToken);
        await EnsureSuccessAsync(response, operation, cancellationToken);

        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        return Deserialize<T>(json, operation)
            ?? throw new MaxioApiException(operation, response.StatusCode, new[] { "Maxio returned an empty response body" });
    }

    private static T? Deserialize<T>(string json, string operation)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return default;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new MaxioApiException(operation, HttpStatusCode.BadGateway,
                new[] { $"Unexpected response format from Maxio ({ex.Message})" });
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, string operation, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var errors = new List<string>();
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("errors", out var errorNode))
                {
                    CollectErrors(errorNode, errors);
                }
            }
            catch (JsonException)
            {
                // A non-JSON error page is still an upstream failure; keep the status code as the signal.
            }
        }

        throw new MaxioApiException(operation, response.StatusCode, errors);
    }

    private static void CollectErrors(JsonElement node, List<string> errors)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.String:
                AddError(node.GetString(), errors);
                break;
            case JsonValueKind.Array:
                foreach (var item in node.EnumerateArray())
                {
                    CollectErrors(item, errors);
                }
                break;
            case JsonValueKind.Object:
                foreach (var property in node.EnumerateObject())
                {
                    CollectErrors(property.Value, errors);
                }
                break;
        }
    }

    private static void AddError(string? error, List<string> errors)
    {
        if (!string.IsNullOrWhiteSpace(error) && !errors.Contains(error, StringComparer.Ordinal))
        {
            errors.Add(error);
        }
    }
}

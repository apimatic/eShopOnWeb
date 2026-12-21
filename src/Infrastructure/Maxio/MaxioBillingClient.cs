using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// HTTP client for the Maxio Billing API (https://&lt;subdomain&gt;.chargify.com).
/// The HttpClient is configured by the DI factory in
/// <see cref="Dependencies.ConfigureServices"/> (base address + Basic auth).
/// </summary>
public class MaxioBillingClient : IMaxioBillingClient
{
    private const int PageSize = 200;
    private const int MaxPages = 20; // safety net: 20 * 200 = 4000 records per listing

    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioBillingClient> _logger;

    public MaxioBillingClient(HttpClient httpClient, ILogger<MaxioBillingClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task<MaxioProductFamily> GetProductFamilyAsync(string productFamilyHandle, CancellationToken cancellationToken = default)
    {
        var response = await _httpClient.GetAsync($"product_families/handle:{Uri.EscapeDataString(productFamilyHandle)}.json", cancellationToken);
        var payload = await ReadAsync(response, cancellationToken);
        var envelope = JsonSerializer.Deserialize<FamilyEnvelope>(payload, MaxioJson.Options);
        return envelope?.ProductFamily
               ?? throw new MaxioApiException((int)response.StatusCode, "Maxio returned an empty product family payload.");
    }

    public async Task<IReadOnlyList<MaxioProduct>> GetFamilyProductsAsync(string productFamilyHandle, CancellationToken cancellationToken = default)
    {
        var products = new List<MaxioProduct>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var response = await _httpClient.GetAsync(
                $"product_families/handle:{Uri.EscapeDataString(productFamilyHandle)}/products.json?per_page={PageSize}&page={page}",
                cancellationToken);
            var payload = await ReadAsync(response, cancellationToken);
            var envelope = JsonSerializer.Deserialize<List<ProductEnvelope>>(payload, MaxioJson.Options);
            if (envelope is null || envelope.Count == 0)
            {
                break;
            }

            foreach (var item in envelope)
            {
                if (item.Product is not null)
                {
                    products.Add(item.Product);
                }
            }

            if (envelope.Count < PageSize)
            {
                break;
            }
        }

        return products;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await _httpClient.GetAsync($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        var payload = await ReadAsync(response, cancellationToken);
        var envelope = JsonSerializer.Deserialize<CustomerEnvelope>(payload, MaxioJson.Options);
        return envelope?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomerRequest request, CancellationToken cancellationToken = default)
    {
        using var content = new StringContent(
            JsonSerializer.Serialize(new { customer = request }, MaxioJson.Options), Encoding.UTF8, "application/json");
        using var response = await _httpClient.PostAsync("customers.json", content, cancellationToken);
        var payload = await ReadAsync(response, cancellationToken);
        var envelope = JsonSerializer.Deserialize<CustomerEnvelope>(payload, MaxioJson.Options);
        return envelope?.Customer
               ?? throw new MaxioApiException((int)response.StatusCode, "Maxio returned an empty customer payload.");
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var subscriptions = new List<MaxioSubscription>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var response = await _httpClient.GetAsync($"customers/{customerId}/subscriptions.json?per_page={PageSize}&page={page}", cancellationToken);
            var payload = await ReadAsync(response, cancellationToken);
            var envelope = JsonSerializer.Deserialize<List<SubscriptionEnvelope>>(payload, MaxioJson.Options);
            if (envelope is null || envelope.Count == 0)
            {
                break;
            }

            subscriptions.AddRange(envelope.Where(e => e.Subscription is not null).Select(e => e.Subscription!));

            if (envelope.Count < PageSize)
            {
                break;
            }
        }

        return subscriptions;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscriptionRequest request, CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["subscription"] = new
            {
                customer_id = request.CustomerId,
                product_handle = request.ProductHandle,
                reference = request.Reference,
                payment_collection_method = request.PaymentCollectionMethod
            }
        };

        if (!string.IsNullOrEmpty(request.UniquenessToken))
        {
            body["uniqueness_token"] = request.UniquenessToken;
        }

        using var content = new StringContent(JsonSerializer.Serialize(body, MaxioJson.Options), Encoding.UTF8, "application/json");
        using var response = await _httpClient.PostAsync("subscriptions.json", content, cancellationToken);
        var payload = await ReadAsync(response, cancellationToken);
        var envelope = JsonSerializer.Deserialize<SubscriptionEnvelope>(payload, MaxioJson.Options);
        return envelope?.Subscription
               ?? throw new MaxioApiException((int)response.StatusCode, "Maxio returned an empty subscription payload.");
    }

    private async Task<string> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var payload = await response.Content.ReadAsStringAsync(cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            return payload;
        }

        _logger.LogWarning("Maxio API request {Method} {Uri} failed with status {StatusCode}: {Body}",
            response.RequestMessage?.Method, response.RequestMessage?.RequestUri, (int)response.StatusCode, payload);

        throw new MaxioApiException((int)response.StatusCode, BuildErrorMessage(response, payload), ParseErrors(payload));
    }

    private static string BuildErrorMessage(HttpResponseMessage response, string payload)
    {
        var errors = ParseErrors(payload);
        var detail = errors.Count > 0 ? string.Join(" ", errors) : payload;
        if (detail.Length > 500)
        {
            detail = detail[..500] + "...";
        }

        return $"Maxio API request {response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.AbsolutePath} " +
               $"failed with status {(int)response.StatusCode}: {detail}";
    }

    private static IReadOnlyList<string> ParseErrors(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return Array.Empty<string>();
        }

        try
        {
            var errorPayload = JsonSerializer.Deserialize<ErrorPayload>(payload, MaxioJson.Options);
            if (errorPayload is not null)
            {
                if (errorPayload.Errors is { Count: > 0 })
                {
                    return errorPayload.Errors;
                }

                if (!string.IsNullOrWhiteSpace(errorPayload.Error))
                {
                    return new[] { errorPayload.Error };
                }
            }
        }
        catch (JsonException)
        {
            // Non-JSON error body (e.g. an HTML error page); fall through.
        }

        return Array.Empty<string>();
    }

    private sealed class ErrorPayload
    {
        public List<string>? Errors { get; set; }
        public string? Error { get; set; }
    }

    private sealed class FamilyEnvelope
    {
        public MaxioProductFamily? ProductFamily { get; set; }
    }

    private sealed class ProductEnvelope
    {
        public MaxioProduct? Product { get; set; }
    }

    private sealed class CustomerEnvelope
    {
        public MaxioCustomer? Customer { get; set; }
    }

    private sealed class SubscriptionEnvelope
    {
        public MaxioSubscription? Subscription { get; set; }
    }
}
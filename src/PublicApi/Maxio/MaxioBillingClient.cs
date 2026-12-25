using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioBillingClient : IMaxioBillingClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;

    public MaxioBillingClient(HttpClient httpClient, Microsoft.Extensions.Options.IOptions<MaxioOptions> options)
    {
        _httpClient = httpClient;
        _options = options.Value;
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsForConfiguredFamilyAsync(CancellationToken cancellationToken)
    {
        var familyHandle = "handle:" + Uri.EscapeDataString(_options.ProductFamilyHandle);
        using var response = await _httpClient.GetAsync($"product_families/{familyHandle}/products.json", cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var products = await response.Content.ReadFromJsonAsync<List<MaxioProductResponse>>(JsonOptions, cancellationToken);
        return products?.Select(item => item.Product).ToArray() ?? Array.Empty<MaxioProduct>();
    }

    public async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync("site.json", cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var body = await response.Content.ReadFromJsonAsync<MaxioSiteResponse>(JsonOptions, cancellationToken);
        return body?.Site ?? throw new InvalidOperationException("Maxio returned an empty site response.");
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = "customers/lookup.json?reference=" + Uri.EscapeDataString(reference);
        using var response = await _httpClient.GetAsync(path, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);
        var body = await response.Content.ReadFromJsonAsync<MaxioCustomerResponse>(JsonOptions, cancellationToken);
        return body?.Customer ?? throw new InvalidOperationException("Maxio returned an empty customer response.");
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(string reference, string email, CancellationToken cancellationToken)
    {
        var body = new MaxioCustomerCreateRequest
        {
            Customer = new MaxioCustomerCreate
            {
                FirstName = "eShopOnWeb",
                LastName = "Subscriber",
                Email = email,
                Reference = reference
            }
        };

        using var response = await _httpClient.PostAsJsonAsync("customers.json", body, JsonOptions, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var created = await response.Content.ReadFromJsonAsync<MaxioCustomerResponse>(JsonOptions, cancellationToken);
        return created?.Customer ?? throw new InvalidOperationException("Maxio returned an empty customer response.");
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync($"customers/{customerId}/subscriptions.json", cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var subscriptions = await response.Content.ReadFromJsonAsync<List<MaxioSubscriptionResponse>>(JsonOptions, cancellationToken);
        return subscriptions?.Select(item => item.Subscription).ToArray() ?? Array.Empty<MaxioSubscription>();
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(string productHandle, long customerId, string reference, string paymentCollectionMethod, CancellationToken cancellationToken)
    {
        var body = new MaxioSubscriptionCreateRequest
        {
            Subscription = new MaxioSubscriptionCreate
            {
                ProductHandle = productHandle,
                CustomerId = customerId,
                Reference = reference,
                PaymentCollectionMethod = paymentCollectionMethod
            }
        };

        using var response = await _httpClient.PostAsJsonAsync("subscriptions.json", body, JsonOptions, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var created = await response.Content.ReadFromJsonAsync<MaxioSubscriptionResponse>(JsonOptions, cancellationToken);
        return created?.Subscription ?? throw new InvalidOperationException("Maxio returned an empty subscription response.");
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var message = await ReadErrorMessageAsync(response, cancellationToken);
        throw new MaxioApiException(response.StatusCode, message);
    }

    private static async Task<string> ReadErrorMessageAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (document.RootElement.TryGetProperty("errors", out var errors))
            {
                var messages = new List<string>();
                CollectErrorMessages(errors, messages);
                if (messages.Count > 0)
                {
                    return string.Join(" ", messages.Distinct(StringComparer.Ordinal));
                }
            }
        }
        catch (JsonException)
        {
            // Some Maxio error responses are plain text; avoid returning an unbounded response body.
        }

        return $"Maxio returned HTTP {(int)response.StatusCode}.";
    }

    private static void CollectErrorMessages(JsonElement value, ICollection<string> messages)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                var message = value.GetString();
                if (!string.IsNullOrWhiteSpace(message))
                {
                    messages.Add(message);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                {
                    CollectErrorMessages(item, messages);
                }
                break;
            case JsonValueKind.Object:
                foreach (var property in value.EnumerateObject())
                {
                    CollectErrorMessages(property.Value, messages);
                }
                break;
        }
    }
}

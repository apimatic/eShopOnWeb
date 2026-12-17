using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioApiClient : IMaxioApiClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly IOptions<MaxioOptions> _options;

    public MaxioApiClient(HttpClient httpClient, IOptions<MaxioOptions> options)
    {
        _httpClient = httpClient;
        _options = options;
    }

    public async Task<IReadOnlyList<MaxioProductFamily>> ListProductFamiliesAsync(CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Get, "product_families.json", null, cancellationToken);
        var envelopes = await ReadAsync<List<ProductFamilyEnvelope>>(response, cancellationToken);
        return envelopes?
            .Select(e => e.ProductFamily)
            .Where(f => f is not null)
            .Select(f => f!)
            .ToList() ?? new List<MaxioProductFamily>();
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsForFamilyAsync(int productFamilyId, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(
            HttpMethod.Get,
            $"product_families/{productFamilyId}/products.json?per_page=200",
            null,
            cancellationToken);
        var envelopes = await ReadAsync<List<ProductEnvelope>>(response, cancellationToken);
        return envelopes?
            .Select(e => e.Product)
            .Where(p => p is not null)
            .Select(p => p!)
            .ToList() ?? new List<MaxioProduct>();
    }

    public async Task<IReadOnlyList<MaxioProductPricePoint>> ListProductPricePointsAsync(int productId, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(
            HttpMethod.Get,
            $"products/{productId}/price_points.json?per_page=200",
            null,
            cancellationToken);
        var body = await ReadAsync<ProductPricePointsResponse>(response, cancellationToken);
        return body?.PricePoints?.ToList() ?? new List<MaxioProductPricePoint>();
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await SendAsync(
                HttpMethod.Get,
                $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
                null,
                cancellationToken);
            var body = await ReadAsync<CustomerEnvelope>(response, cancellationToken);
            return body?.Customer;
        }
        catch (MaxioApiException ex) when (ex.UpstreamStatusCode == (int)HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(CreateCustomerBody customer, CancellationToken cancellationToken = default)
    {
        var payload = new CreateCustomerEnvelope { Customer = customer };
        using var response = await SendAsync(HttpMethod.Post, "customers.json", payload, cancellationToken);
        var body = await ReadAsync<CustomerEnvelope>(response, cancellationToken);
        if (body?.Customer is null)
        {
            throw new BillingException("Maxio returned an empty customer response.", 502);
        }

        return body.Customer;
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(
            HttpMethod.Get,
            $"customers/{customerId}/subscriptions.json",
            null,
            cancellationToken);
        var envelopes = await ReadAsync<List<SubscriptionEnvelope>>(response, cancellationToken);
        return envelopes?
            .Select(e => e.Subscription)
            .Where(s => s is not null)
            .Select(s => s!)
            .ToList() ?? new List<MaxioSubscription>();
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(CreateSubscriptionBody subscription, CancellationToken cancellationToken = default)
    {
        var payload = new CreateSubscriptionEnvelope { Subscription = subscription };
        using var response = await SendAsync(HttpMethod.Post, "subscriptions.json", payload, cancellationToken);
        var body = await ReadAsync<SubscriptionEnvelope>(response, cancellationToken);
        if (body?.Subscription is null)
        {
            throw new BillingException("Maxio returned an empty subscription response.", 502);
        }

        return body.Subscription;
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string relativePath,
        object? payload,
        CancellationToken cancellationToken)
    {
        var options = _options.Value;
        var baseUrl = options.ResolveBaseUrl();
        var uri = new Uri($"{baseUrl}/{relativePath.TrimStart('/')}");

        using var request = new HttpRequestMessage(method, uri);
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{options.ApiKey}:x"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (payload is not null)
        {
            request.Content = JsonContent.Create(payload, options: JsonOptions);
        }

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingException("The request to Maxio timed out.", 504);
        }
        catch (HttpRequestException ex)
        {
            throw new BillingException($"Unable to reach the Maxio API: {ex.Message}", 502);
        }

        if (!response.IsSuccessStatusCode)
        {
            var statusCode = (int)response.StatusCode;
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            response.Dispose();
            throw new MaxioApiException(statusCode, BuildErrorMessage(statusCode, body));
        }

        return response;
    }

    private static async Task<T?> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            return default;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken);
    }

    private static string BuildErrorMessage(int statusCode, string responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return $"Maxio API returned HTTP {statusCode}.";
        }

        try
        {
            using var document = JsonDocument.Parse(responseBody);
            var messages = new List<string>();
            CollectErrorMessages(document.RootElement, messages);
            if (messages.Count > 0)
            {
                return $"Maxio API returned HTTP {statusCode}: {string.Join("; ", messages.Distinct())}";
            }
        }
        catch (JsonException)
        {
        }

        var snippet = responseBody.Length > 1000 ? responseBody[..1000] + "..." : responseBody;
        return $"Maxio API returned HTTP {statusCode}: {snippet}";
    }

    private static void CollectErrorMessages(JsonElement element, List<string> messages)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                var text = element.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    messages.Add(text);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    CollectErrorMessages(item, messages);
                }
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.NameEquals("errors") || property.NameEquals("error"))
                    {
                        CollectErrorMessages(property.Value, messages);
                    }
                    else if (property.Value.ValueKind == JsonValueKind.String)
                    {
                        var value = property.Value.GetString();
                        if (!string.IsNullOrWhiteSpace(value))
                        {
                            messages.Add($"{property.Name}: {value}");
                        }
                    }
                    else if (property.Value.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
                    {
                        var nested = new List<string>();
                        CollectErrorMessages(property.Value, nested);
                        if (nested.Count > 0)
                        {
                            messages.AddRange(nested.Select(n => $"{property.Name}: {n}"));
                        }
                    }
                }
                break;
        }
    }
}

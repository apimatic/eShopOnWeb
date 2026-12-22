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
using Microsoft.eShopWeb.Infrastructure.Services.Maxio.Models;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio;

/// <summary>
/// Hand-written typed client for Maxio Advanced Billing, built strictly against the
/// OpenAPI specification in maxio-spec/ (the authoritative contract):
///  - Auth: HTTP Basic, username = API key, password = "x" (spec securitySchemes.BasicAuth).
///  - Base URL: derived from the site subdomain (spec default server "https://{site}.chargify.com")
///    or overridden via Maxio:BaseUrl.
///  - Endpoints/params/schemas: products.json, customers.json, customers/lookup.json,
///    customers/{id}/subscriptions.json, subscriptions.json.
///  - Errors: spec error models ({ "errors": [ ... ] }) surfaced as MaxioApiException.
/// </summary>
public sealed class MaxioBillingClient : IMaxioBillingClient
{
    // Spec: per_page parameter — "Default value is 20. The maximum allowed values is 200".
    private const int PageSize = 200;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;

    public MaxioBillingClient(HttpClient httpClient, IOptions<MaxioOptions> options)
    {
        var maxioOptions = options.Value;

        if (string.IsNullOrWhiteSpace(maxioOptions.ApiKey))
        {
            throw new InvalidOperationException(
                "Maxio integration is not configured: Maxio:ApiKey is missing. " +
                "Set it via user-secrets or environment (e.g. MAXIO_API_KEY loaded into user-secrets).");
        }

        _httpClient = httpClient;

        // Spec: "The username is a Maxio Chargify API key. The password is x."
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{maxioOptions.ApiKey}:x"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        _httpClient.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken = default)
    {
        var products = new List<MaxioProduct>();
        var page = 1;

        while (true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"products.json?per_page={PageSize}&page={page}");
            using var response = await SendAsync(request, cancellationToken);

            var batch = await ReadAsync<List<ProductEnvelope>>(response, cancellationToken) ?? new List<ProductEnvelope>();
            products.AddRange(batch.Select(envelope => envelope.Product));

            if (batch.Count < PageSize)
            {
                break;
            }

            page++;
        }

        return products;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}");

        using var response = await _httpClient.SendAsync(request, cancellationToken);

        // The spec documents only the 200 response for lookup; a missing reference is a 404,
        // which we normalize to null so callers can treat "not found" as a normal state.
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, cancellationToken);

        var envelope = await ReadAsync<CustomerEnvelope>(response, cancellationToken);
        return envelope?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioNewCustomer customer, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "customers.json")
        {
            Content = CreateJsonContent(new { customer })
        };

        using var response = await SendAsync(request, cancellationToken);

        var envelope = await ReadAsync<CustomerEnvelope>(response, cancellationToken)
            ?? throw new MaxioApiException((int)response.StatusCode, Array.Empty<string>(), "Empty response body.");

        return envelope.Customer;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioNewSubscription subscription, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "subscriptions.json")
        {
            Content = CreateJsonContent(new { subscription })
        };

        using var response = await SendAsync(request, cancellationToken);

        var envelope = await ReadAsync<SubscriptionEnvelope>(response, cancellationToken)
            ?? throw new MaxioApiException((int)response.StatusCode, Array.Empty<string>(), "Empty response body.");

        return envelope.Subscription;
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"customers/{customerId}/subscriptions.json");

        using var response = await SendAsync(request, cancellationToken);

        var envelopes = await ReadAsync<List<SubscriptionEnvelope>>(response, cancellationToken);
        if (envelopes is null)
        {
            return Array.Empty<MaxioSubscription>();
        }

        return envelopes.Select(envelope => envelope.Subscription).ToList();
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await _httpClient.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return response;
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = response.Content is null
            ? null
            : await response.Content.ReadAsStringAsync(cancellationToken);

        throw new MaxioApiException((int)response.StatusCode, ParseErrors(body), body);
    }

    private static async Task<T?> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken);
    }

    private static HttpContent CreateJsonContent(object payload)
    {
        var content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json");
        return content;
    }

    /// <summary>
    /// Parses the spec's error models. Error-List-Response carries an "errors" array of strings;
    /// anything else (or an unparseable body) falls back to the raw body as a single message.
    /// </summary>
    private static IReadOnlyList<string> ParseErrors(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errors) &&
                errors.ValueKind == JsonValueKind.Array)
            {
                var messages = new List<string>();
                foreach (var error in errors.EnumerateArray())
                {
                    messages.Add(error.ValueKind == JsonValueKind.String
                        ? error.GetString()!
                        : error.GetRawText());
                }

                return messages;
            }
        }
        catch (JsonException)
        {
            // Fall through to the raw-body fallback.
        }

        return new[] { body };
    }

    // Response envelopes: list/read endpoints wrap each resource in a single-key object
    // ({"product": {...}}, {"customer": {...}}, {"subscription": {...}}) per the spec schemas.
    private sealed class ProductEnvelope
    {
        public MaxioProduct Product { get; set; } = null!;
    }

    private sealed class CustomerEnvelope
    {
        public MaxioCustomer Customer { get; set; } = null!;
    }

    private sealed class SubscriptionEnvelope
    {
        public MaxioSubscription Subscription { get; set; } = null!;
    }
}
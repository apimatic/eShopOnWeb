using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio.Dto;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Hand-written client for the Maxio Advanced Billing operations eShopOnWeb needs.
/// Built strictly against the Maxio OpenAPI specification (maxio-spec/): HTTP Basic
/// authentication (username = API key, password = "x"), JSON request/response bodies,
/// and the "errors" error models documented in the spec.
/// </summary>
public class MaxioApiClient : IMaxioApiClient
{
    private const string ApiKeyPassword = "x";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioApiClient> _logger;

    public MaxioApiClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioApiClient> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));

        var maxioOptions = options?.Value ?? throw new ArgumentNullException(nameof(options));

        _httpClient.BaseAddress = new Uri(maxioOptions.ResolveBaseUrl());
        _httpClient.Timeout = TimeSpan.FromSeconds(30);

        // Maxio OpenAPI spec: BasicAuth — "The username is a Maxio Chargify API key. The password is x."
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{maxioOptions.ResolveApiKey()}:{ApiKeyPassword}"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        _httpClient.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListFamilyProductsAsync(string familyIdOrHandle, CancellationToken cancellationToken = default)
    {
        // GET /product_families/{product_family_id}/products.json
        // product_family_id: "Either the product family's id or its handle prefixed with `handle:`".
        var response = await _httpClient.GetAsync($"product_families/{familyIdOrHandle}/products.json", cancellationToken);
        var body = await ReadBodyAsync(response, cancellationToken);

        EnsureSuccess(response, body, nameof(ListFamilyProductsAsync));

        var products = Deserialize<List<MaxioProductEnvelope>>(body) ?? new List<MaxioProductEnvelope>();
        var result = new List<MaxioProduct>(products.Count);
        foreach (var envelope in products)
        {
            if (envelope.Product is not null)
            {
                result.Add(envelope.Product);
            }
        }

        return result;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        // GET /customers/lookup.json?reference=... (Read Customer by Reference)
        if (string.IsNullOrWhiteSpace(reference))
        {
            throw new ArgumentException("A customer reference is required.", nameof(reference));
        }

        var response = await _httpClient.GetAsync($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            response.Dispose();
            return null;
        }

        var body = await ReadBodyAsync(response, cancellationToken);
        EnsureSuccess(response, body, nameof(FindCustomerByReferenceAsync));

        var envelope = Deserialize<MaxioCustomerEnvelope>(body);
        return envelope?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken = default)
    {
        // POST /customers.json (Create Customer)
        var payload = new MaxioCreateCustomerRequest { Customer = customer };
        var response = await _httpClient.PostAsync(
            "customers.json",
            new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json"),
            cancellationToken);

        var body = await ReadBodyAsync(response, cancellationToken);
        EnsureSuccess(response, body, nameof(CreateCustomerAsync));

        var envelope = Deserialize<MaxioCustomerEnvelope>(body);
        return envelope?.Customer
            ?? throw new MaxioApiException(response.StatusCode, new[] { "Maxio returned an empty customer response." }, body);
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        // GET /customers/{customer_id}/subscriptions.json (List Customer Subscriptions)
        var response = await _httpClient.GetAsync($"customers/{customerId}/subscriptions.json", cancellationToken);
        var body = await ReadBodyAsync(response, cancellationToken);

        EnsureSuccess(response, body, nameof(ListCustomerSubscriptionsAsync));

        var subscriptions = Deserialize<List<MaxioSubscriptionEnvelope>>(body) ?? new List<MaxioSubscriptionEnvelope>();
        var result = new List<MaxioSubscription>(subscriptions.Count);
        foreach (var envelope in subscriptions)
        {
            if (envelope.Subscription is not null)
            {
                result.Add(envelope.Subscription);
            }
        }

        return result;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscription subscription, CancellationToken cancellationToken = default)
    {
        // POST /subscriptions.json (Create Subscription)
        var payload = new MaxioCreateSubscriptionRequest { Subscription = subscription };
        var response = await _httpClient.PostAsync(
            "subscriptions.json",
            new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json"),
            cancellationToken);

        var body = await ReadBodyAsync(response, cancellationToken);
        EnsureSuccess(response, body, nameof(CreateSubscriptionAsync));

        var envelope = Deserialize<MaxioSubscriptionEnvelope>(body);
        return envelope?.Subscription
            ?? throw new MaxioApiException(response.StatusCode, new[] { "Maxio returned an empty subscription response." }, body);
    }

    private static async Task<string> ReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        using (response)
        {
            return await response.Content.ReadAsStringAsync(cancellationToken);
        }
    }

    private static void EnsureSuccess(HttpResponseMessage response, string body, string operation)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        throw new MaxioApiException(response.StatusCode, ParseErrors(body), body);
    }

    /// <summary>
    /// Parses Maxio error bodies per the spec's error models: { "errors": [ "msg", ... ] }
    /// (Error-List-Response) or { "errors": { "field": "msg" | ["msg", ...] } }
    /// (Customer-Error-Response / Error-String-Map).
    /// </summary>
    private static IReadOnlyList<string> ParseErrors(string body)
    {
        var errors = new List<string>();

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errorsElement))
            {
                switch (errorsElement.ValueKind)
                {
                    case JsonValueKind.Array:
                        foreach (var item in errorsElement.EnumerateArray())
                        {
                            errors.Add(item.ToString());
                        }

                        break;
                    case JsonValueKind.Object:
                        foreach (var property in errorsElement.EnumerateObject())
                        {
                            if (property.Value.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var item in property.Value.EnumerateArray())
                                {
                                    errors.Add($"{property.Name}: {item}");
                                }
                            }
                            else
                            {
                                errors.Add($"{property.Name}: {property.Value}");
                            }
                        }

                        break;
                    default:
                        errors.Add(errorsElement.ToString());
                        break;
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON (or empty) — fall through to the raw body.
        }

        if (errors.Count == 0 && !string.IsNullOrWhiteSpace(body))
        {
            errors.Add(body);
        }

        return errors;
    }

    private T? Deserialize<T>(string body) where T : class
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(body, JsonOptions);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Failed to deserialize a Maxio API response.");
            throw;
        }
    }
}
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Hand-written client for the Maxio Advanced Billing REST API, built against the
/// authoritative OpenAPI specification in maxio-spec/. Authentication is HTTP Basic with
/// the API key as the username and "x" as the password (spec: securitySchemes.BasicAuth),
/// which is applied by the typed-HttpClient registration in <see cref="MaxioServiceCollectionExtensions"/>.
/// </summary>
public class MaxioBillingClient : IMaxioBillingClient
{
    private const int ProductsPerPage = 200; // maximum allowed per the spec's per_page parameter
    private const int MaxProductPages = 100; // safety valve against runaway pagination

    private readonly HttpClient _httpClient;

    public MaxioBillingClient(HttpClient httpClient)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            throw new ArgumentException("A customer reference is required.", nameof(reference));
        }

        var url = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        try
        {
            var envelope = await GetAsync<MaxioCustomerEnvelope>(url, cancellationToken).ConfigureAwait(false);
            return envelope?.Customer;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 404)
        {
            // The lookup endpoint returns a single match; 404 means "no such customer".
            return null;
        }
    }

    public async Task<MaxioCustomer> EnsureCustomerAsync(string reference, string email, string firstName, string lastName,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            throw new ArgumentException("A customer reference is required.", nameof(reference));
        }

        var existing = await FindCustomerByReferenceAsync(reference, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            return existing;
        }

        var request = new MaxioCreateCustomerRequest
        {
            Customer = new MaxioCustomerInput
            {
                FirstName = firstName,
                LastName = lastName,
                Email = email,
                Reference = reference
            }
        };

        try
        {
            var envelope = await PostAsync<MaxioCustomerEnvelope>("customers.json", request, cancellationToken).ConfigureAwait(false);
            return envelope?.Customer ?? throw new MaxioApiException(200, Array.Empty<string>(), "Maxio returned an empty customer payload.");
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 422)
        {
            // The spec guarantees at most one customer per reference value; a 422 here
            // most likely means a concurrent request already created it. Re-look-up.
            var raced = await FindCustomerByReferenceAsync(reference, cancellationToken).ConfigureAwait(false);
            if (raced is not null)
            {
                return raced;
            }

            throw;
        }
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken = default)
    {
        var products = new List<MaxioProduct>();

        for (var page = 1; page <= MaxProductPages; page++)
        {
            var batch = await GetAsync<List<MaxioProductEnvelope>>(
                $"products.json?per_page={ProductsPerPage}&page={page}", cancellationToken).ConfigureAwait(false);

            if (batch is null || batch.Count == 0)
            {
                break;
            }

            foreach (var envelope in batch)
            {
                if (envelope.Product is not null)
                {
                    products.Add(envelope.Product);
                }
            }

            if (batch.Count < ProductsPerPage)
            {
                break;
            }
        }

        return products;
    }

    public async Task<MaxioProduct?> GetProductAsync(long productId, CancellationToken cancellationToken = default)
    {
        try
        {
            var envelope = await GetAsync<MaxioProductEnvelope>($"products/{productId}.json", cancellationToken).ConfigureAwait(false);
            return envelope?.Product;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    public async Task<MaxioProduct?> GetProductByHandleAsync(string productHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(productHandle))
        {
            throw new ArgumentException("A product handle is required.", nameof(productHandle));
        }

        try
        {
            var url = $"products/handle/{Uri.EscapeDataString(productHandle)}.json";
            var envelope = await GetAsync<MaxioProductEnvelope>(url, cancellationToken).ConfigureAwait(false);
            return envelope?.Product;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<MaxioPricePoint>> ListProductPricePointsAsync(long productId, CancellationToken cancellationToken = default)
    {
        var envelope = await GetAsync<MaxioPricePointsEnvelope>(
            $"products/{productId}/price_points.json", cancellationToken).ConfigureAwait(false);

        return envelope?.PricePoints ?? (IReadOnlyList<MaxioPricePoint>)Array.Empty<MaxioPricePoint>();
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var envelopes = await GetAsync<List<MaxioSubscriptionEnvelope>>(
            $"customers/{customerId}/subscriptions.json", cancellationToken).ConfigureAwait(false);

        if (envelopes is null)
        {
            return Array.Empty<MaxioSubscription>();
        }

        var subscriptions = new List<MaxioSubscription>(envelopes.Count);
        foreach (var envelope in envelopes)
        {
            if (envelope.Subscription is not null)
            {
                subscriptions.Add(envelope.Subscription);
            }
        }

        return subscriptions;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionInput subscription, CancellationToken cancellationToken = default)
    {
        if (subscription is null)
        {
            throw new ArgumentNullException(nameof(subscription));
        }

        var request = new MaxioCreateSubscriptionRequest { Subscription = subscription };
        var envelope = await PostAsync<MaxioSubscriptionEnvelope>("subscriptions.json", request, cancellationToken).ConfigureAwait(false);
        return envelope?.Subscription ?? throw new MaxioApiException(201, Array.Empty<string>(), "Maxio returned an empty subscription payload.");
    }

    private async Task<T?> GetAsync<T>(string relativeUrl, CancellationToken cancellationToken) where T : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, relativeUrl);
        request.Headers.Accept.ParseAdd("application/json");

        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(stream, MaxioJson.Options, cancellationToken).ConfigureAwait(false);
    }

    private async Task<T?> PostAsync<T>(string relativeUrl, object body, CancellationToken cancellationToken) where T : class
    {
        var json = JsonSerializer.Serialize(body, MaxioJson.Options);
        using var request = new HttpRequestMessage(HttpMethod.Post, relativeUrl)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.ParseAdd("application/json");

        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await JsonSerializer.DeserializeAsync<T>(stream, MaxioJson.Options, cancellationToken).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        EnsureConfigured();

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            // Treat connectivity problems as a bad-gateway style upstream failure.
            throw new MaxioApiException(502, Array.Empty<string>(), $"Could not reach the Maxio API: {ex.Message}");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw await BuildApiExceptionAsync(response, cancellationToken).ConfigureAwait(false);
        }

        return response;
    }

    private void EnsureConfigured()
    {
        if (_httpClient.BaseAddress is null || _httpClient.DefaultRequestHeaders.Authorization is null)
        {
            throw new MaxioConfigurationException(
                "Maxio is not configured. Set Maxio:ApiKey plus either Maxio:BaseUrl or Maxio:Subdomain " +
                "(with Maxio:Environment of 'US' or 'EU') in configuration, user-secrets, or the " +
                "MAXIO_API_KEY / MAXIO_SITE_SUBDOMAIN / MAXIO_DEFAULT_PRODUCT_FAMILY environment variables.");
        }
    }

    private static async Task<MaxioApiException> BuildApiExceptionAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        string? body = null;
        try
        {
            body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Diagnostics only; the status code alone is enough to raise the exception.
        }

        var errors = ParseErrorMessages(body);
        return new MaxioApiException((int)response.StatusCode, errors, body);
    }

    /// <summary>
    /// Parses the Maxio error payload. The spec models errors both as a flat list
    /// ({"errors": ["..."]}) and as a map ({"errors": {"field": ["..."]}}).
    /// </summary>
    private static IReadOnlyList<string> ParseErrorMessages(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errors))
            {
                var messages = new List<string>();

                if (errors.ValueKind == JsonValueKind.Array)
                {
                    foreach (var entry in errors.EnumerateArray())
                    {
                        if (entry.ValueKind == JsonValueKind.String)
                        {
                            messages.Add(entry.GetString()!);
                        }
                        else if (entry.ValueKind == JsonValueKind.Object)
                        {
                            messages.Add(entry.ToString());
                        }
                    }
                }
                else if (errors.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in errors.EnumerateObject())
                    {
                        if (property.Value.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var entry in property.Value.EnumerateArray())
                            {
                                if (entry.ValueKind == JsonValueKind.String)
                                {
                                    messages.Add($"{property.Name}: {entry.GetString()}");
                                }
                            }
                        }
                        else if (property.Value.ValueKind == JsonValueKind.String)
                        {
                            messages.Add($"{property.Name}: {property.Value.GetString()}");
                        }
                    }
                }
                else if (errors.ValueKind == JsonValueKind.String)
                {
                    messages.Add(errors.GetString()!);
                }

                if (messages.Count > 0)
                {
                    return messages;
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON (e.g. an HTML error page from a proxy); fall through to the raw body.
        }

        return new[] { MaxioApiException.Truncate(body!, 500) };
    }
}
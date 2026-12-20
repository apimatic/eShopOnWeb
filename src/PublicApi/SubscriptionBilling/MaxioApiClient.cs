using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>
/// Typed client for the Maxio Advanced Billing REST API.
/// Verified against Maxio's OpenAPI 3.1 export (developers.maxio.com/static/exports)
/// and the sandbox site. Authentication is HTTP Basic with the API key as username and
/// "x" as password. Handles (never numeric ids) are used to identify catalog entities.
/// </summary>
public sealed class MaxioApiClient
{
    private const int PageSize = 50;
    private const int MaxPages = 20;
    private static readonly TimeSpan[] ReadRetryDelays =
    {
        TimeSpan.FromMilliseconds(250),
        TimeSpan.FromMilliseconds(750),
        TimeSpan.FromMilliseconds(1500)
    };

    private readonly HttpClient _httpClient;
    private readonly IOptions<MaxioSettings> _settings;
    private readonly string? _environment;
    private readonly ILogger<MaxioApiClient> _logger;

    public MaxioApiClient(
        HttpClient httpClient,
        IOptions<MaxioSettings> settings,
        IConfiguration configuration,
        ILogger<MaxioApiClient> logger)
    {
        _httpClient = httpClient;
        _settings = settings;
        _environment = configuration["MAXIO_ENVIRONMENT"];
        _logger = logger;
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken = default)
    {
        var family = _settings.Value.ProductFamilyHandle;
        EnsureConfigured();

        var products = new List<MaxioProduct>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var path = $"product_families/handle:{Uri.EscapeDataString(family)}/products.json" +
                       $"?page={page}&per_page={PageSize}&include_archived=false";
            using var response = await SendAsync(() => CreateRequest(HttpMethod.Get, path), retryReads: true, cancellationToken);
            var batch = await ReadEnvelopeBodyAsync<List<ProductEnvelope>>(response, cancellationToken);

            products.AddRange(batch.Select(e => e.Product));
            if (batch.Count < PageSize) break;
        }

        return products;
    }

    public async Task<MaxioCustomer?> LookupCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        using var response = await SendAsync(() => CreateRequest(HttpMethod.Get, path), retryReads: true, cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound) return null;

        var envelope = await ReadEnvelopeBodyAsync<CustomerEnvelope>(response, cancellationToken);
        return envelope.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(
        string reference,
        string email,
        string firstName,
        string lastName,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var payload = new
        {
            customer = new
            {
                first_name = firstName,
                last_name = lastName,
                email,
                reference
            }
        };
        using var response = await SendAsync(
            () => CreateRequest(HttpMethod.Post, "customers.json", payload),
            retryReads: false,
            cancellationToken);

        var envelope = await ReadEnvelopeBodyAsync<CustomerEnvelope>(response, cancellationToken);
        return envelope.Customer;
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(
        int customerId,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        using var response = await SendAsync(
            () => CreateRequest(HttpMethod.Get, $"customers/{customerId}/subscriptions.json"),
            retryReads: true,
            cancellationToken);

        var envelopes = await ReadEnvelopeBodyAsync<List<SubscriptionEnvelope>>(response, cancellationToken);
        return envelopes.Select(e => e.Subscription).ToList();
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        int customerId,
        string productHandle,
        string subscriptionReference,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        // The seeded plans do not require a payment method, so no card/token is sent.
        // "remittance" is Maxio's documented collection method for this case.
        var payload = new
        {
            subscription = new
            {
                customer_id = customerId,
                product_handle = productHandle,
                reference = subscriptionReference,
                payment_collection_method = "remittance"
            }
        };
        using var response = await SendAsync(
            () => CreateRequest(HttpMethod.Post, "subscriptions.json", payload),
            retryReads: false,
            cancellationToken);

        var envelope = await ReadEnvelopeBodyAsync<SubscriptionEnvelope>(response, cancellationToken);
        return envelope.Subscription;
    }

    private void EnsureConfigured()
    {
        var missing = _settings.Value.GetMissingSettings();
        if (missing.Count > 0) throw new MaxioNotConfiguredException(missing);
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string path, object? payload = null)
    {
        var settings = _settings.Value;
        EnsureConfigured();

        var root = MaxioSettings.BuildBaseUrl(settings, _environment);
        var uri = new Uri(root.TrimEnd('/') + "/" + path.TrimStart('/'), UriKind.Absolute);
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{settings.ApiKey}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (payload is not null)
        {
            request.Content = JsonContent.Create(payload, options: MaxioJson.Options);
        }

        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(
        Func<HttpRequestMessage> requestFactory,
        bool retryReads,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = requestFactory();
            var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);

            var transient = retryReads &&
                            (response.StatusCode == HttpStatusCode.TooManyRequests ||
                              (int)response.StatusCode >= 500);
            if (!transient || attempt >= ReadRetryDelays.Length)
            {
                return response;
            }

            var delay = ReadRetryDelays[attempt];
            _logger.LogWarning("Maxio GET {Path} returned {Status}; retrying in {Delay}ms (attempt {Attempt}).",
                request.RequestUri?.AbsolutePath, (int)response.StatusCode, delay.TotalMilliseconds, attempt + 1);
            response.Dispose();
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<T> ReadEnvelopeBodyAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            var errors = await ExtractErrorsAsync(response, cancellationToken).ConfigureAwait(false);
            throw new MaxioApiException(response.StatusCode, errors, response.RequestMessage?.RequestUri?.AbsolutePath ?? "unknown");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var result = await JsonSerializer.DeserializeAsync<T>(stream, MaxioJson.Options, cancellationToken).ConfigureAwait(false);
        if (result is null)
        {
            throw new MaxioApiException(response.StatusCode, new[] { "Empty response from Maxio" },
                response.RequestMessage?.RequestUri?.AbsolutePath ?? "unknown");
        }

        return result;
    }

    private static async Task<IReadOnlyList<string>> ExtractErrorsAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(body)) return new[] { response.ReasonPhrase ?? "Unknown Maxio error" };

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.String) return new[] { root.GetString() ?? body };

            if (root.TryGetProperty("errors", out var errors))
            {
                return errors.ValueKind switch
                {
                    JsonValueKind.String => new[] { errors.GetString() ?? body },
                    JsonValueKind.Array => errors.EnumerateArray()
                        .Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() ?? string.Empty : e.ToString())
                        .Where(e => e.Length > 0)
                        .ToList(),
                    _ => new[] { errors.ToString() }
                };
            }
        }
        catch (JsonException)
        {
            // Non-JSON error body: fall through to the truncated raw text.
        }

        return new[] { body.Length > 500 ? body[..500] : body };
    }
}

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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// HTTP Basic authenticated Billing API client (API key as user name, "X" as password).
/// </summary>
public sealed class MaxioClient : IMaxioClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;

        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey}:X"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task<IReadOnlyList<MaxioProductWire>> ListProductsAsync(CancellationToken cancellationToken)
    {
        // The family path accepts either a numeric id or "handle:<handle>", so no
        // site-specific numeric ids are ever stored by this integration.
        var path = $"product_families/handle:{Uri.EscapeDataString(_options.ProductFamilyHandle)}/products.json?per_page=200";
        var json = await SendAsync(HttpMethod.Get, path, payload: null, allowNotFound: false, cancellationToken);
        return ParseList<MaxioProductEnvelope>(json).Select(x => x.Product).ToList();
    }

    public async Task<MaxioCustomerWire?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var json = await SendAsync(HttpMethod.Get, path, payload: null, allowNotFound: true, cancellationToken);
        if (string.IsNullOrWhiteSpace(json)) return null;

        return JsonSerializer.Deserialize<MaxioCustomerEnvelope>(json, JsonOptions)?.Customer;
    }

    public async Task<MaxioCustomerWire> CreateCustomerAsync(MaxioCreateCustomerRequest request, CancellationToken cancellationToken)
    {
        var json = await SendAsync(HttpMethod.Post, "customers.json", request, allowNotFound: false, cancellationToken);
        return JsonSerializer.Deserialize<MaxioCustomerEnvelope>(json, JsonOptions)?.Customer
               ?? throw new MaxioApiException(HttpStatusCode.BadGateway, "Maxio returned an empty customer response.");
    }

    public async Task<MaxioSubscriptionWire?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var json = await SendAsync(HttpMethod.Get, path, payload: null, allowNotFound: true, cancellationToken);
        if (string.IsNullOrWhiteSpace(json)) return null;

        return JsonSerializer.Deserialize<MaxioSubscriptionEnvelope>(json, JsonOptions)?.Subscription;
    }

    public async Task<IReadOnlyList<MaxioSubscriptionWire>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        var json = await SendAsync(HttpMethod.Get, $"customers/{customerId}/subscriptions.json", null, false, cancellationToken);
        return ParseList<MaxioSubscriptionEnvelope>(json).Select(x => x.Subscription).ToList();
    }

    public async Task<MaxioSubscriptionWire> CreateSubscriptionAsync(MaxioCreateSubscriptionRequest request, CancellationToken cancellationToken)
    {
        var json = await SendAsync(HttpMethod.Post, "subscriptions.json", request, false, cancellationToken);
        return JsonSerializer.Deserialize<MaxioSubscriptionEnvelope>(json, JsonOptions)?.Subscription
               ?? throw new MaxioApiException(HttpStatusCode.BadGateway, "Maxio returned an empty subscription response.");
    }

    private async Task<string> SendAsync(HttpMethod method, string path, object? payload, bool allowNotFound, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        if (payload is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json");
        }

        using var response = await _httpClient.SendAsync(request, cancellationToken);

        if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
        {
            return string.Empty; // Lookup endpoints answer 404 with an empty body.
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var message = FormatError(response.StatusCode, body);
            _logger.LogWarning("Maxio request {Method} failed with {Status}: {Message}", method, (int)response.StatusCode, message);
            throw new MaxioApiException(response.StatusCode, message);
        }

        return body;
    }

    private static string FormatError(HttpStatusCode statusCode, string body)
    {
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                var envelope = JsonSerializer.Deserialize<MaxioErrorEnvelope>(body, JsonOptions);
                if (envelope is not null && envelope.Errors.ValueKind != JsonValueKind.Undefined)
                {
                    var errors = envelope.Errors;
                    var details = errors.ValueKind switch
                    {
                        JsonValueKind.Array => string.Join("; ", errors.EnumerateArray().Select(e => e.ToString())),
                        JsonValueKind.Object => string.Join("; ", errors.EnumerateObject()
                            .SelectMany(p => p.Value.ValueKind == JsonValueKind.Array
                                ? p.Value.EnumerateArray().Select(v => v.ToString())
                                : new[] { p.Value.ToString() })),
                        _ => errors.ToString()
                    };

                    if (!string.IsNullOrWhiteSpace(details))
                    {
                        return $"Maxio {(int)statusCode}: {details}";
                    }
                }
            }
            catch (JsonException)
            {
                // Fall through to the raw (truncated) body.
            }

            return $"Maxio {(int)statusCode}: {Truncate(body, 500)}";
        }

        return $"Maxio {(int)statusCode}: {statusCode}";
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength] + "…";

    private static List<T> ParseList<T>(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new List<T>();

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        // Billing API list endpoints return a JSON array of envelopes; some
        // documentation describes the same payload under an "items" member.
        var elements = root.ValueKind == JsonValueKind.Array
            ? root.EnumerateArray()
            : root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("items", out var items)
                && items.ValueKind == JsonValueKind.Array
                    ? items.EnumerateArray()
                    : Enumerable.Empty<JsonElement>();

        return elements
            .Select(e => e.Deserialize<T>(JsonOptions))
            .Where(x => x is not null)
            .Select(x => x!)
            .ToList();
    }
}

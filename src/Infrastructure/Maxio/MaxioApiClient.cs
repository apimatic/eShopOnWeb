using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// HTTP client built directly from maxio-spec/maxio/openapi.yaml. It implements only the
/// operations used by the subscription feature; all paths, parameters, payloads and the
/// BasicAuth scheme come from that specification.
/// </summary>
public sealed class MaxioApiClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioApiClient> _logger;
    private readonly string _baseUrl;

    public MaxioApiClient(HttpClient httpClient, IOptions<MaxioSettings> options, ILogger<MaxioApiClient> logger)
    {
        _httpClient = httpClient;
        _settings = options.Value;
        _logger = logger;

        // Configuration is validated when a call is made (in SendAsync) so DI
        // resolution never fails before an endpoint can translate the error to 502.
        _baseUrl = !string.IsNullOrWhiteSpace(_settings.BaseUrl)
            ? _settings.BaseUrl
            : !string.IsNullOrWhiteSpace(_settings.Subdomain)
                ? $"https://{_settings.Subdomain}.chargify.com" // spec servers template
                : string.Empty;
    }

    internal Task<List<MaxioProduct>> ListProductsInFamilyAsync(string familyHandle, CancellationToken cancellationToken) =>
        // GET /product_families/{product_family_id}/products.json ; the spec accepts
        // either a numeric id or a handle prefixed with "handle:".
        ReadAllPagesAsync(async (page, ct) =>
        {
            var path = $"product_families/handle:{Uri.EscapeDataString(familyHandle)}/products.json?per_page={PageSize}&page={page}";
            var envelopes = await SendAsync<List<MaxioProductResponse>>(HttpMethod.Get, path, null, "listProductsForProductFamily", ct)
                ?? new List<MaxioProductResponse>();
            return envelopes.Where(e => e.Product is not null).Select(e => e.Product!).ToList();
        }, cancellationToken);

    internal Task<List<MaxioPricePoint>> ListPricePointsAsync(long productId, CancellationToken cancellationToken) =>
        // GET /products/{product_id}/price_points.json
        ReadAllPagesAsync(async (page, ct) =>
        {
            var path = $"products/{productId}/price_points.json?currency_prices=true&per_page={PageSize}&page={page}";
            var response = await SendAsync<MaxioPricePointsResponse>(HttpMethod.Get, path, null, "listProductPricePoints", ct);
            return response?.PricePoints ?? new List<MaxioPricePoint>();
        }, cancellationToken);

    internal async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        // GET /customers/lookup.json?reference=... (404 when the customer does not exist)
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            null, "readCustomerByReference", cancellationToken, allowNotFound: true);
        return response?.Customer;
    }

    internal async Task<MaxioCustomer> CreateCustomerAsync(string email, string reference, CancellationToken cancellationToken)
    {
        // POST /customers.json ; first_name, last_name and email are required by the spec.
        var localPart = email.Split('@')[0];
        var request = new CreateMaxioCustomerRequest
        {
            Customer = new CreateMaxioCustomerFields
            {
                FirstName = localPart,
                LastName = "eShopOnWeb",
                Email = email,
                Reference = reference
            }
        };
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Post, "customers.json", request, "createCustomer", cancellationToken);
        return response?.Customer
            ?? throw new MaxioApiException(HttpStatusCode.BadGateway, "Maxio createCustomer returned an empty customer.");
    }

    internal Task<List<MaxioSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken) =>
        // GET /subscriptions.json?customer_id=... (numeric customer id filter from the spec)
        ReadAllPagesAsync(async (page, ct) =>
        {
            var path = $"subscriptions.json?customer_id={customerId}&per_page={PageSize}&page={page}";
            var envelopes = await SendAsync<List<MaxioSubscriptionResponse>>(HttpMethod.Get, path, null, "listSubscriptions", ct)
                ?? new List<MaxioSubscriptionResponse>();
            return envelopes.Where(e => e.Subscription is not null).Select(e => e.Subscription!).ToList();
        }, cancellationToken);

    private const int PageSize = 200;
    private const int MaxPages = 25;

    /// <summary>Follows the spec's page/per_page parameters so dedup checks see every record.</summary>
    private static async Task<List<T>> ReadAllPagesAsync<T>(Func<int, CancellationToken, Task<List<T>>> fetchPage,
        CancellationToken cancellationToken)
    {
        var all = new List<T>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await fetchPage(page, cancellationToken);
            all.AddRange(batch);
            if (batch.Count < PageSize)
            {
                break;
            }
        }
        return all;
    }

    internal async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        // GET /subscriptions/lookup.json?reference=...
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}",
            null, "findSubscription", cancellationToken, allowNotFound: true);
        return response?.Subscription;
    }

    internal async Task<MaxioSubscription> CreateSubscriptionAsync(long customerId, long productId, long pricePointId,
        string reference, DateTimeOffset nextBillingAt, CancellationToken cancellationToken)
    {
        // POST /subscriptions.json . No payment profile is sent. Per the spec, a future
        // next_billing_at means no trial/initial charge and no payment captured at all.
        var request = new CreateMaxioSubscriptionRequest
        {
            Subscription = new CreateMaxioSubscriptionFields
            {
                CustomerId = customerId,
                ProductId = productId,
                ProductPricePointId = pricePointId,
                NextBillingAt = nextBillingAt.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ"),
                Reference = reference
            }
        };
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Post, "subscriptions.json", request, "createSubscription", cancellationToken);
        return response?.Subscription
            ?? throw new MaxioApiException(HttpStatusCode.BadGateway, "Maxio createSubscription returned an empty subscription.");
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string relativePath, object? body, string operation,
        CancellationToken cancellationToken, bool allowNotFound = false) where T : class
    {
        if (string.IsNullOrWhiteSpace(_settings.ApiKey))
        {
            throw new MaxioApiException(HttpStatusCode.ServiceUnavailable,
                "Maxio is not configured: 'Maxio:ApiKey' is missing.");
        }
        if (string.IsNullOrWhiteSpace(_baseUrl))
        {
            throw new MaxioApiException(HttpStatusCode.ServiceUnavailable,
                "Maxio is not configured: set 'Maxio:Subdomain' or 'Maxio:BaseUrl'.");
        }

        using var request = new HttpRequestMessage(method, new Uri(_baseUrl.TrimEnd('/') + "/" + relativePath));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_settings.ApiKey}:x")));
        request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: JsonOptions);
        }

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            throw new MaxioApiException(HttpStatusCode.ServiceUnavailable,
                $"Unable to reach the Maxio API while calling {operation}.", ex);
        }

        using (response)
        {
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var detail = ExtractError(content);
                _logger.LogWarning("Maxio {Operation} failed with {StatusCode}: {Detail}", operation, (int)response.StatusCode, detail);
                throw new MaxioApiException(response.StatusCode, $"Maxio {operation} failed ({(int)response.StatusCode}): {detail}");
            }

            if (string.IsNullOrWhiteSpace(content))
            {
                return null;
            }

            try
            {
                return JsonSerializer.Deserialize<T>(content, JsonOptions);
            }
            catch (JsonException ex)
            {
                throw new MaxioApiException(HttpStatusCode.BadGateway,
                    $"Maxio {operation} returned a response that does not match the OpenAPI contract.", ex);
            }
        }
    }

    private static string ExtractError(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return "no error details returned";
        }

        try
        {
            using var document = JsonDocument.Parse(content);
            if (!document.RootElement.TryGetProperty("errors", out var errors))
            {
                return Truncate(content);
            }

            return errors.ValueKind switch
            {
                JsonValueKind.String => errors.GetString() ?? string.Empty,
                JsonValueKind.Array => string.Join("; ", errors.EnumerateArray().Select(e => e.ToString())),
                JsonValueKind.Object => string.Join("; ", errors.EnumerateObject()
                    .SelectMany(p => p.Value.ValueKind == JsonValueKind.Array
                        ? p.Value.EnumerateArray().Select(v => $"{p.Name}: {v}")
                        : new[] { $"{p.Name}: {p.Value}" })),
                _ => Truncate(content)
            };
        }
        catch (JsonException)
        {
            return Truncate(content);
        }
    }

    private static string Truncate(string value) => value.Length <= 500 ? value : value[..500] + "…";
}

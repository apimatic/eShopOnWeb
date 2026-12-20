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
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed record MaxioSubscriptionRequest(
    int CustomerId,
    int? ProductId,
    string? ProductHandle,
    int? PricePointId,
    string? PricePointHandle,
    string Reference);

/// <summary>
/// Hand-written client for the operations used by this feature. Every path, parameter,
/// request field and response field is taken from maxio-spec/maxio/openapi.yaml.
/// </summary>
internal interface IMaxioClient
{
    Task<IReadOnlyList<MaxioProduct>> ListFamilyProductsAsync(string familyHandle, CancellationToken cancellationToken);

    Task<IReadOnlyList<MaxioPricePoint>> ListPricePointsAsync(int productId, CancellationToken cancellationToken);

    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken);

    Task<MaxioCustomer> CreateCustomerAsync(string reference, string email, CancellationToken cancellationToken);

    Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken);

    Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionRequest request, CancellationToken cancellationToken);

    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken);
}

internal sealed class MaxioClient : IMaxioClient
{
    private const int MaxPageSize = 200;
    private const int MaxPages = 20;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioClient> _logger;
    private readonly Uri _baseAddress;

    public MaxioClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;

        var configuredBase = _options.GetBaseAddress();
        var normalizedBase = configuredBase.EndsWith('/') ? configuredBase : configuredBase + "/";
        if (!Uri.TryCreate(normalizedBase, UriKind.Absolute, out _baseAddress))
        {
            throw new OptionsValidationException(nameof(MaxioOptions), typeof(MaxioOptions),
                new[] { "Maxio:BaseUrl must be an absolute URL when supplied." });
        }

        // OpenAPI securityScheme BasicAuth: username = Maxio API key, password = "x".
        _httpClient.BaseAddress = _baseAddress;
        _httpClient.Timeout = TimeSpan.FromSeconds(30);
        var basicValue = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey}:x"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", basicValue);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListFamilyProductsAsync(string familyHandle, CancellationToken cancellationToken)
    {
        // GET /product_families/{product_family_id}/products.json — the path parameter accepts
        // either a numeric id or "handle:<handle>"; handles are stable across re-seeds.
        var path = $"product_families/handle:{Uri.EscapeDataString(familyHandle)}/products.json";
        var products = new List<MaxioProduct>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var pagePath = QueryHelpers.AddQueryString(path, new Dictionary<string, string>
            {
                ["page"] = page.ToString(),
                ["per_page"] = MaxPageSize.ToString()
            });

            var batch = await SendAsync<List<MaxioProductResponse>>(HttpMethod.Get, pagePath, null, cancellationToken)
                        ?? new List<MaxioProductResponse>();
            products.AddRange(batch.Where(item => item.Product is not null).Select(item => item.Product!));

            if (batch.Count < MaxPageSize)
            {
                break;
            }
        }

        return products;
    }

    public async Task<IReadOnlyList<MaxioPricePoint>> ListPricePointsAsync(int productId, CancellationToken cancellationToken)
    {
        // GET /products/{product_id}/price_points.json
        var path = $"products/{productId}/price_points.json";
        var pricePoints = new List<MaxioPricePoint>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var pagePath = QueryHelpers.AddQueryString(path, new Dictionary<string, string>
            {
                ["page"] = page.ToString(),
                ["per_page"] = MaxPageSize.ToString(),
                // The standalone filter[type] parameter is an array of Price-Point-Type values.
                ["filter[type]"] = "catalog,default,custom"
            });

            var batch = await SendAsync<MaxioPricePointsResponse>(HttpMethod.Get, pagePath, null, cancellationToken);
            if (batch is null)
            {
                break;
            }

            pricePoints.AddRange(batch.PricePoints);
            if (batch.PricePoints.Count < MaxPageSize)
            {
                break;
            }
        }

        return pricePoints;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        // GET /customers/lookup.json?reference=... — exact lookup; 404 means no customer yet.
        var path = QueryHelpers.AddQueryString("customers/lookup.json",
            new Dictionary<string, string> { ["reference"] = reference });
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Get, path, null, cancellationToken,
            returnNullOnNotFound: true);
        return response?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(string reference, string email, CancellationToken cancellationToken)
    {
        // POST /customers.json — Create-Customer requires first_name, last_name and email;
        // the spec guarantees reference uniqueness and documents it as the app's customer id.
        var body = new
        {
            customer = new
            {
                first_name = "eShopOnWeb",
                last_name = "Customer",
                email,
                reference
            }
        };

        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Post, "customers.json", body, cancellationToken)
                       ?? throw new MaxioApiException(HttpStatusCode.BadGateway, "Maxio returned an empty customer response.");
        return response.Customer ?? throw new MaxioApiException(HttpStatusCode.BadGateway,
            "Maxio returned a customer response without a customer.");
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        // GET /subscriptions/lookup.json?reference=... — 404 is documented for this operation.
        var path = QueryHelpers.AddQueryString("subscriptions/lookup.json",
            new Dictionary<string, string> { ["reference"] = reference });
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Get, path, null, cancellationToken,
            returnNullOnNotFound: true);
        return response?.Subscription;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionRequest request, CancellationToken cancellationToken)
    {
        // POST /subscriptions.json — no payment attributes and payment_collection_method
        // "remittance" (a documented Collection-Method value) for plans with no payment required.
        var payload = new Dictionary<string, object?>
        {
            ["customer_id"] = request.CustomerId,
            ["payment_collection_method"] = "remittance",
            ["reference"] = request.Reference
        };

        // Handles are stable across re-seeds; fall back to the numeric ids the spec also accepts.
        if (!string.IsNullOrWhiteSpace(request.ProductHandle))
        {
            payload["product_handle"] = request.ProductHandle;
        }
        else if (request.ProductId.HasValue)
        {
            payload["product_id"] = request.ProductId.Value;
        }

        if (!string.IsNullOrWhiteSpace(request.PricePointHandle))
        {
            payload["product_price_point_handle"] = request.PricePointHandle;
        }
        else if (request.PricePointId.HasValue)
        {
            payload["product_price_point_id"] = request.PricePointId.Value;
        }

        var body = new { subscription = payload };
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Post, "subscriptions.json", body, cancellationToken)
                       ?? throw new MaxioApiException(HttpStatusCode.BadGateway, "Maxio returned an empty subscription response.");
        return response.Subscription ?? throw new MaxioApiException(HttpStatusCode.BadGateway,
            "Maxio returned a subscription response without a subscription.");
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        // GET /customers/{customer_id}/subscriptions.json — returns an array of
        // Subscription-Response objects; the spec declares no query parameters for it.
        var response = await SendAsync<List<MaxioSubscriptionResponse>>(
            HttpMethod.Get, $"customers/{customerId}/subscriptions.json", null, cancellationToken);
        return response is null
            ? Array.Empty<MaxioSubscription>()
            : response.Where(item => item.Subscription is not null).Select(item => item.Subscription!).ToList();
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string relativePath, object? body,
        CancellationToken cancellationToken, bool returnNullOnNotFound = false)
    {
        var uri = new Uri(_baseAddress, relativePath);
        using var request = new HttpRequestMessage(method, uri);
        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8,
                "application/json");
        }

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new MaxioApiException(HttpStatusCode.BadGateway,
                "Could not reach the Maxio billing service. Please try again later.", innerException: ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioApiException(HttpStatusCode.GatewayTimeout,
                "The Maxio billing service timed out. Please try again later.", innerException: ex);
        }

        using (response)
        {
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                if (returnNullOnNotFound && response.StatusCode == HttpStatusCode.NotFound)
                {
                    return default;
                }

                var message = SummarizeErrors(response.StatusCode, responseBody);
                _logger.LogWarning("Maxio {Method} {Path} failed: {Status} {Message}", method,
                    uri.AbsolutePath, (int)response.StatusCode, message);
                throw new MaxioApiException(response.StatusCode, message, responseBody);
            }

            if (string.IsNullOrWhiteSpace(responseBody) || responseBody == "null")
            {
                return default;
            }

            try
            {
                return JsonSerializer.Deserialize<T>(responseBody, JsonOptions);
            }
            catch (JsonException ex)
            {
                _logger.LogError(ex, "Could not deserialize Maxio response from {Path}", uri.AbsolutePath);
                throw new MaxioApiException(HttpStatusCode.BadGateway,
                    "Maxio returned a response that could not be understood.", responseBody, ex);
            }
        }
    }

    private static string SummarizeErrors(HttpStatusCode statusCode, string responseBody)
    {
        const int maxLength = 400;
        var fallback = $"Maxio returned {(int)statusCode} ({statusCode}).";
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return fallback;
        }

        try
        {
            using var document = JsonDocument.Parse(responseBody);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errors))
            {
                var messages = new List<string>();
                switch (errors.ValueKind)
                {
                    case JsonValueKind.String:
                        AddMessage(messages, errors.GetString());
                        break;
                    case JsonValueKind.Array:
                        foreach (var item in errors.EnumerateArray())
                        {
                            AddMessage(messages, item.ValueKind == JsonValueKind.String ? item.GetString() : null);
                        }
                        break;
                    case JsonValueKind.Object:
                        foreach (var property in errors.EnumerateObject())
                        {
                            if (property.Value.ValueKind == JsonValueKind.String)
                            {
                                AddMessage(messages, property.Value.GetString());
                            }
                            else if (property.Value.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var item in property.Value.EnumerateArray())
                                {
                                    AddMessage(messages, item.ValueKind == JsonValueKind.String ? item.GetString() : null);
                                }
                            }
                        }
                        break;
                }

                if (messages.Count > 0)
                {
                    return Truncate(string.Join("; ", messages), maxLength);
                }
            }
        }
        catch (JsonException)
        {
            // Fall through to the raw (truncated) body below.
        }

        return $"{fallback} {Truncate(responseBody, maxLength)}";
    }

    private static void AddMessage(List<string> messages, string? message)
    {
        if (!string.IsNullOrWhiteSpace(message))
        {
            messages.Add(message.Trim());
        }
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength] + "…";
}

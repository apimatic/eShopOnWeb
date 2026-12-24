using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// HttpClient-based implementation of the Maxio Advanced Billing API.
/// Uses HTTP Basic auth (API key as user name, "x" as password) as documented at
/// https://ahshaikh.mintlify.app/introduction/authentication.
/// </summary>
public sealed class MaxioClient : IMaxioClient
{
    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ILogger<MaxioClient> _logger;
    private readonly object _configurationLock = new object();
    private bool _isConfigured;

    public MaxioClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _httpClient = httpClient;
        _options = options;
        _logger = logger;
    }

    public async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        var response = await SendAsync(HttpMethod.Get, "site.json", null, cancellationToken);
        EnsureSuccess(response, "read site");
        var envelope = Deserialize<MaxioSiteEnvelope>(response, "read site");
        return envelope.Site ?? throw new MaxioApiException(HttpStatusCode.BadGateway, new[] { "Maxio returned an empty site payload." }, "site.json");
    }

    public async Task<IReadOnlyList<MaxioProduct>> GetProductsAsync(string productFamilyHandle, CancellationToken cancellationToken)
    {
        var path = $"product_families/handle:{Uri.EscapeDataString(productFamilyHandle)}/products.json?per_page=200";
        var response = await SendAsync(HttpMethod.Get, path, null, cancellationToken);
        EnsureSuccess(response, "list products");
        var trimmed = response.Body.TrimStart();
        var items = trimmed.StartsWith("[", StringComparison.Ordinal)
            ? Deserialize<List<MaxioProductEnvelope>>(response, "list products")
            : Deserialize<MaxioProductListEnvelope>(response, "list products").Items;

        return items
            .Where(item => item.Product != null)
            .Select(item => item.Product!)
            .ToList();
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await SendAsync(HttpMethod.Get, path, null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        EnsureSuccess(response, "lookup customer");
        if (string.IsNullOrWhiteSpace(response.Body))
        {
            return null;
        }

        return Deserialize<MaxioCustomerEnvelope>(response, "lookup customer").Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerInput customer, CancellationToken cancellationToken)
    {
        var payload = new MaxioCustomerCreateEnvelope { Customer = customer };
        var response = await SendAsync(HttpMethod.Post, "customers.json", payload, cancellationToken);
        EnsureSuccess(response, "create customer");
        var envelope = Deserialize<MaxioCustomerEnvelope>(response, "create customer");
        return envelope.Customer ?? throw new MaxioApiException(HttpStatusCode.BadGateway, new[] { "Maxio returned an empty customer payload." }, "customers.json");
    }

    public async Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var path = $"customers/{customerId}/subscriptions.json";
        var response = await SendAsync(HttpMethod.Get, path, null, cancellationToken);
        EnsureSuccess(response, "list customer subscriptions");
        if (string.IsNullOrWhiteSpace(response.Body))
        {
            return Array.Empty<MaxioSubscription>();
        }

        var trimmed = response.Body.TrimStart();
        var items = trimmed.StartsWith("[", StringComparison.Ordinal)
            ? Deserialize<List<MaxioSubscriptionEnvelope>>(response, "list customer subscriptions")
            : Deserialize<MaxioSubscriptionListEnvelope>(response, "list customer subscriptions").Items;

        return items
            .Where(item => item.Subscription != null)
            .Select(item => item.Subscription!)
            .ToList();
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionInput subscription, string uniquenessToken, CancellationToken cancellationToken)
    {
        var payload = new MaxioSubscriptionCreateEnvelope
        {
            Subscription = subscription,
            UniquenessToken = uniquenessToken
        };

        var response = await SendAsync(HttpMethod.Post, "subscriptions.json", payload, cancellationToken);
        EnsureSuccess(response, "create subscription");
        var envelope = Deserialize<MaxioSubscriptionEnvelope>(response, "create subscription");
        return envelope.Subscription ?? throw new MaxioApiException(HttpStatusCode.BadGateway, new[] { "Maxio returned an empty subscription payload." }, "subscriptions.json");
    }

    private async Task<MaxioApiResponse> SendAsync(HttpMethod method, string path, object? payload, CancellationToken cancellationToken)
    {
        EnsureConfigured();

        using var request = new HttpRequestMessage(method, path);
        if (payload != null)
        {
            var json = JsonSerializer.Serialize(payload, JsonOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        try
        {
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
            var body = response.Content == null ? string.Empty : await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Maxio request {Method} {Path} returned {StatusCode}",
                    method,
                    path,
                    (int)response.StatusCode);
            }

            return new MaxioApiResponse(response.StatusCode, body);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException ex)
        {
            _logger.LogWarning(ex, "Maxio request {Method} {Path} timed out", method, path);
            throw new MaxioApiException(HttpStatusCode.GatewayTimeout, new[] { "The billing service did not respond in time." }, path);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Maxio request {Method} {Path} could not be completed", method, path);
            throw new MaxioApiException(HttpStatusCode.BadGateway, new[] { "The billing service could not be reached." }, path);
        }
    }

    private static void EnsureSuccess(MaxioApiResponse response, string operation)
    {
        if ((int)response.StatusCode >= 200 && (int)response.StatusCode <= 299)
        {
            return;
        }

        var errors = ParseErrors(response.Body, response.StatusCode);
        throw new MaxioApiException(response.StatusCode, errors, operation);
    }

    private static T Deserialize<T>(MaxioApiResponse response, string operation)
    {
        if (string.IsNullOrWhiteSpace(response.Body))
        {
            throw new MaxioApiException(HttpStatusCode.BadGateway, new[] { $"Maxio returned an empty response for {operation}." }, operation);
        }

        try
        {
            var result = JsonSerializer.Deserialize<T>(response.Body, JsonOptions);
            if (result == null)
            {
                throw new MaxioApiException(HttpStatusCode.BadGateway, new[] { $"Maxio returned an unreadable response for {operation}." }, operation);
            }

            return result;
        }
        catch (JsonException ex)
        {
            throw new MaxioApiException(HttpStatusCode.BadGateway, new[] { $"Maxio returned malformed JSON for {operation}: {ex.Message}" }, operation);
        }
    }

    private static IReadOnlyList<string> ParseErrors(string body, HttpStatusCode statusCode)
    {
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.TryGetProperty("errors", out var errors))
                {
                    return FlattenErrors(errors);
                }

                if (document.RootElement.TryGetProperty("error", out var error))
                {
                    return FlattenErrors(error);
                }
            }
            catch (JsonException)
            {
                // Fall through to the generic status-based message.
            }
        }

        return new[] { $"Maxio returned HTTP {(int)statusCode} ({statusCode})." };
    }

    private static IReadOnlyList<string> FlattenErrors(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Array:
                return element.EnumerateArray().SelectMany(FlattenErrors).ToList();
            case JsonValueKind.Object:
                return element.EnumerateObject().SelectMany(property => FlattenErrors(property.Value)).ToList();
            case JsonValueKind.String:
                return new[] { element.GetString() ?? string.Empty };
            default:
                return new[] { element.ToString() };
        }
    }

    private void EnsureConfigured()
    {
        if (_isConfigured)
        {
            return;
        }

        lock (_configurationLock)
        {
            if (_isConfigured)
            {
                return;
            }

            var options = _options.Value;
            if (string.IsNullOrWhiteSpace(options.ApiKey))
            {
                throw new MaxioConfigurationException("Maxio:ApiKey is not configured.");
            }

            if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
            {
                throw new MaxioConfigurationException("Maxio:ProductFamilyHandle is not configured.");
            }

            var baseUrl = options.BaseUrl;
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                if (string.IsNullOrWhiteSpace(options.Subdomain))
                {
                    throw new MaxioConfigurationException("Maxio:Subdomain is not configured (or set Maxio:BaseUrl).");
                }

                baseUrl = $"https://{options.Subdomain}.chargify.com";
            }

            if (!baseUrl.EndsWith("/", StringComparison.Ordinal))
            {
                baseUrl += "/";
            }

            try
            {
                _httpClient.BaseAddress = new Uri(baseUrl, UriKind.Absolute);
            }
            catch (UriFormatException)
            {
                throw new MaxioConfigurationException("Maxio:BaseUrl must be an absolute URI.");
            }

            _httpClient.Timeout = TimeSpan.FromSeconds(100);
            _httpClient.DefaultRequestHeaders.Accept.Clear();
            _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Basic",
                Convert.ToBase64String(Encoding.ASCII.GetBytes($"{options.ApiKey}:x")));
            _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("eShopOnWeb-MaxioBilling/1.0");

            _isConfigured = true;
        }
    }

    private sealed record MaxioApiResponse(HttpStatusCode StatusCode, string Body);

    private sealed class MaxioCustomerCreateEnvelope
    {
        public MaxioCustomerInput? Customer { get; set; }
    }

    private sealed class MaxioSubscriptionCreateEnvelope
    {
        public MaxioSubscriptionInput? Subscription { get; set; }
        public string? UniquenessToken { get; set; }
    }
}
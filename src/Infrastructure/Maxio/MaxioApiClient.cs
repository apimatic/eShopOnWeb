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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Plain-HTTP Maxio Advanced Billing client. Basic authentication uses the API key
/// as the username and "x" as the password, per Maxio's documentation. The key is
/// only ever placed on the outgoing Authorization header; it is never logged.
/// </summary>
public sealed class MaxioApiClient : IMaxioApiClient
{
    private const int MaxErrorLength = 600;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IOptions<MaxioSettings> _settings;
    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioApiClient> _logger;

    public MaxioApiClient(IOptions<MaxioSettings> settings, HttpClient httpClient, ILogger<MaxioApiClient> logger)
    {
        _settings = settings;
        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task<MaxioProductFamilyEnvelope> GetProductFamilyByHandleAsync(string handle, CancellationToken cancellationToken)
    {
        var path = $"product_families/handle:{Uri.EscapeDataString(handle)}.json";
        return await SendAsync<MaxioProductFamilyEnvelope>(HttpMethod.Get, path, null, false, cancellationToken)
            ?? throw new MaxioApiException(HttpStatusCode.OK, "Maxio returned an empty product family response.", path);
    }

    public async Task<IReadOnlyList<MaxioProductEnvelope>> ListProductsAsync(long productFamilyId, int page, int perPage, CancellationToken cancellationToken)
    {
        var path = $"product_families/{productFamilyId}/products.json?page={page}&per_page={perPage}";
        var result = await SendAsync<List<MaxioProductEnvelope>>(HttpMethod.Get, path, null, false, cancellationToken);
        return result ?? new List<MaxioProductEnvelope>();
    }

    public async Task<MaxioPricePointListEnvelope> ListPricePointsAsync(long productId, int page, int perPage, CancellationToken cancellationToken)
    {
        var path = $"products/{productId}/price_points.json?page={page}&per_page={perPage}";
        return await SendAsync<MaxioPricePointListEnvelope>(HttpMethod.Get, path, null, false, cancellationToken)
            ?? throw new MaxioApiException(HttpStatusCode.OK, "Maxio returned an empty price point response.", path);
    }

    public Task<MaxioCustomerEnvelope?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        return SendAsync<MaxioCustomerEnvelope>(HttpMethod.Get, path, null, true, cancellationToken);
    }

    public async Task<MaxioCustomerEnvelope> CreateCustomerAsync(MaxioCreateCustomerRequest request, CancellationToken cancellationToken)
    {
        const string path = "customers.json";
        return await SendAsync<MaxioCustomerEnvelope>(HttpMethod.Post, path, request, false, cancellationToken)
            ?? throw new MaxioApiException(HttpStatusCode.OK, "Maxio returned an empty customer response.", path);
    }

    public Task<MaxioSubscriptionEnvelope?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        return SendAsync<MaxioSubscriptionEnvelope>(HttpMethod.Get, path, null, true, cancellationToken);
    }

    public async Task<MaxioSubscriptionEnvelope> CreateSubscriptionAsync(MaxioCreateSubscriptionRequest request, CancellationToken cancellationToken)
    {
        const string path = "subscriptions.json";
        return await SendAsync<MaxioSubscriptionEnvelope>(HttpMethod.Post, path, request, false, cancellationToken)
            ?? throw new MaxioApiException(HttpStatusCode.OK, "Maxio returned an empty subscription response.", path);
    }

    public async Task<IReadOnlyList<MaxioSubscriptionEnvelope>> ListCustomerSubscriptionsAsync(long customerId, int page, int perPage, CancellationToken cancellationToken)
    {
        var path = $"customers/{customerId}/subscriptions.json?page={page}&per_page={perPage}";
        var result = await SendAsync<List<MaxioSubscriptionEnvelope>>(HttpMethod.Get, path, null, false, cancellationToken);
        return result ?? new List<MaxioSubscriptionEnvelope>();
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body, bool allowNotFound, CancellationToken cancellationToken)
        where T : class
    {
        using var request = new HttpRequestMessage(method, $"{ResolveBaseUrl()}/{path.TrimStart('/')}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = CreateBasicAuthentication();

        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: JsonOptions);
        }

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound && allowNotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new MaxioApiException(response.StatusCode, BuildErrorMessage(response, responseBody), path);
        }

        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(responseBody, JsonOptions);
        }
        catch (JsonException ex)
        {
            // Log the path and status only; response bodies may contain shopper data.
            _logger.LogWarning(ex, "Could not read Maxio response for {Path} (status {Status})", path, (int)response.StatusCode);
            throw new MaxioApiException(response.StatusCode, $"Maxio returned a response that could not be read ({(int)response.StatusCode}, {path}).", path);
        }
    }

    private AuthenticationHeaderValue CreateBasicAuthentication()
    {
        var apiKey = _settings.Value.ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new MaxioConfigurationException("Maxio:ApiKey is not configured.");
        }

        var token = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{apiKey}:x"));
        return new AuthenticationHeaderValue("Basic", token);
    }

    private string ResolveBaseUrl()
    {
        var settings = _settings.Value;
        var configuredBaseUrl = settings.BaseUrl;

        if (!string.IsNullOrWhiteSpace(configuredBaseUrl))
        {
            if (!Uri.TryCreate(configuredBaseUrl, UriKind.Absolute, out var parsed) ||
                (parsed.Scheme != Uri.UriSchemeHttps && parsed.Scheme != Uri.UriSchemeHttp))
            {
                throw new MaxioConfigurationException("Maxio:BaseUrl must be an absolute http(s) URL.");
            }

            return configuredBaseUrl.TrimEnd('/');
        }

        if (string.IsNullOrWhiteSpace(settings.Subdomain))
        {
            throw new MaxioConfigurationException("Maxio:Subdomain is not configured and Maxio:BaseUrl was not supplied.");
        }

        // MAXIO_ENVIRONMENT selects the regional API host. Maxio documents US as
        // {site}.chargify.com and EU as {site}.ebilling.maxio.com.
        var hostSuffix = string.Equals(settings.Region, "EU", StringComparison.OrdinalIgnoreCase)
            ? "ebilling.maxio.com"
            : "chargify.com";

        return $"https://{settings.Subdomain}.{hostSuffix}";
    }

    private static string BuildErrorMessage(HttpResponseMessage response, string responseBody)
    {
        var details = ExtractErrors(responseBody);
        var reason = string.IsNullOrWhiteSpace(details) ? $"Maxio request failed ({(int)response.StatusCode})." : details;
        return reason.Length <= MaxErrorLength ? reason : reason[..MaxErrorLength];
    }

    private static string ExtractErrors(string responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return string.Empty;
        }

        try
        {
            using var document = JsonDocument.Parse(responseBody);
            if (!document.RootElement.TryGetProperty("errors", out var errors))
            {
                return string.Empty;
            }

            if (errors.ValueKind == JsonValueKind.Array)
            {
                return string.Join("; ", errors.EnumerateArray().Select(item => item.GetString() ?? item.ToString()));
            }

            if (errors.ValueKind == JsonValueKind.Object)
            {
                return string.Join("; ", errors.EnumerateObject().SelectMany(property =>
                    property.Value.ValueKind == JsonValueKind.Array
                        ? property.Value.EnumerateArray().Select(item => item.GetString() ?? item.ToString())
                        : new[] { property.Value.GetString() ?? property.Value.ToString() }));
            }

            return errors.GetString() ?? errors.ToString();
        }
        catch (JsonException)
        {
            return string.Empty;
        }
    }
}

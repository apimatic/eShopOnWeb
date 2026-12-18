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
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public interface IMaxioBillingClient
{
    Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default);

    Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomerRequest request, string? uniquenessToken, CancellationToken cancellationToken = default);

    Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MaxioProduct>> ListProductsForFamilyAsync(CancellationToken cancellationToken = default);

    Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscriptionRequest request, string? uniquenessToken, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);
}

public sealed class MaxioBillingClient : IMaxioBillingClient
{
    private const int MaxPageSize = 200;
    private const int MaxPages = 50;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new MaxioDateTimeOffsetConverter() }
    };

    private readonly HttpClient _httpClient;
    private readonly IOptionsMonitor<MaxioOptions> _optionsMonitor;

    public MaxioBillingClient(HttpClient httpClient, IOptionsMonitor<MaxioOptions> optionsMonitor)
    {
        _httpClient = httpClient;
        _optionsMonitor = optionsMonitor;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            throw new ArgumentException("Customer reference is required.", nameof(reference));
        }

        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        using var response = await SendWithRetryAsync(HttpMethod.Get, path, null, null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw await CreateApiExceptionAsync(response, cancellationToken);
        }

        var envelope = await DeserializeAsync<MaxioCustomerEnvelope>(response, cancellationToken);
        return envelope?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomerRequest request, string? uniquenessToken, CancellationToken cancellationToken = default)
    {
        var payload = new MaxioCreateCustomerEnvelope
        {
            Customer = request,
            UniquenessToken = uniquenessToken
        };

        using var response = await SendWithRetryAsync(HttpMethod.Post, "customers.json", payload, uniquenessToken, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw await CreateApiExceptionAsync(response, cancellationToken);
        }

        var envelope = await DeserializeAsync<MaxioCustomerEnvelope>(response, cancellationToken);
        return envelope?.Customer
            ?? throw new MaxioApiException(response.StatusCode, new[] { "Maxio did not return a customer." }, string.Empty);
    }

    public async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken = default)
    {
        using var response = await SendWithRetryAsync(HttpMethod.Get, "site.json", null, null, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw await CreateApiExceptionAsync(response, cancellationToken);
        }

        var envelope = await DeserializeAsync<MaxioSiteEnvelope>(response, cancellationToken);
        return envelope?.Site
            ?? throw new MaxioApiException(response.StatusCode, new[] { "Maxio did not return site information." }, string.Empty);
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsForFamilyAsync(CancellationToken cancellationToken = default)
    {
        var familyHandle = _optionsMonitor.CurrentValue.ProductFamilyHandle?.Trim();
        if (string.IsNullOrWhiteSpace(familyHandle))
        {
            throw new MaxioConfigurationException("Maxio:ProductFamilyHandle is not configured.");
        }

        var products = new List<MaxioProduct>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var path = $"product_families/handle:{Uri.EscapeDataString(familyHandle)}/products.json" +
                       $"?per_page={MaxPageSize}&page={page}&include_archived=false";
            using var response = await SendWithRetryAsync(HttpMethod.Get, path, null, null, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw await CreateApiExceptionAsync(response, cancellationToken);
            }

            var envelopes = await DeserializeAsync<List<MaxioProductEnvelope>>(response, cancellationToken) ?? new();
            var pageProducts = envelopes
                .Where(e => e.Product is not null)
                .Select(e => e.Product!)
                .ToList();

            products.AddRange(pageProducts);
            if (pageProducts.Count < MaxPageSize)
            {
                break;
            }
        }

        return products;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscriptionRequest request, string? uniquenessToken, CancellationToken cancellationToken = default)
    {
        var payload = new MaxioCreateSubscriptionEnvelope
        {
            Subscription = request,
            UniquenessToken = uniquenessToken
        };

        using var response = await SendWithRetryAsync(HttpMethod.Post, "subscriptions.json", payload, uniquenessToken, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw await CreateApiExceptionAsync(response, cancellationToken);
        }

        var envelope = await DeserializeAsync<MaxioSubscriptionEnvelope>(response, cancellationToken);
        return envelope?.Subscription
            ?? throw new MaxioApiException(response.StatusCode, new[] { "Maxio did not return a subscription." }, string.Empty);
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var path = $"customers/{customerId}/subscriptions.json";
        using var response = await SendWithRetryAsync(HttpMethod.Get, path, null, null, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw await CreateApiExceptionAsync(response, cancellationToken);
        }

        var envelopes = await DeserializeAsync<List<MaxioSubscriptionEnvelope>>(response, cancellationToken) ?? new();
        return envelopes
            .Where(e => e.Subscription is not null)
            .Select(e => e.Subscription!)
            .ToList();
    }

    private async Task<HttpResponseMessage> SendWithRetryAsync(
        HttpMethod method,
        string relativePath,
        object? payload,
        string? uniquenessToken,
        CancellationToken cancellationToken)
    {
        var uri = BuildUri(relativePath);
        var canRetry = method == HttpMethod.Get || uniquenessToken is not null;
        var maxAttempts = canRetry ? 3 : 1;

        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            using var request = new HttpRequestMessage(method, uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", BuildBasicAuthValue());
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            if (payload is not null)
            {
                var json = JsonSerializer.Serialize(payload, JsonOptions);
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }

            try
            {
                var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (!IsTransient(response.StatusCode) || attempt == maxAttempts - 1)
                {
                    return response;
                }

                var delay = GetRetryDelay(response, attempt);
                response.Dispose();
                await Task.Delay(delay, cancellationToken);
            }
            catch (HttpRequestException) when (attempt < maxAttempts - 1)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250 * (attempt + 1)), cancellationToken);
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested && attempt < maxAttempts - 1)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250 * (attempt + 1)), cancellationToken);
            }
            catch (HttpRequestException)
            {
                throw new MaxioApiException(HttpStatusCode.BadGateway, new[] { "Unable to reach the Maxio billing API." }, string.Empty);
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new MaxioApiException(HttpStatusCode.GatewayTimeout, new[] { "The Maxio billing API request timed out." }, string.Empty);
            }
        }

        throw new MaxioApiException(HttpStatusCode.BadGateway, new[] { "Unable to reach the Maxio billing API." }, string.Empty);
    }

    private Uri BuildUri(string relativePath)
    {
        var baseUrl = ResolveBaseUrl();
        var normalizedBase = baseUrl.EndsWith("/", StringComparison.Ordinal) ? baseUrl : baseUrl + "/";
        var combined = normalizedBase + relativePath.TrimStart('/');
        if (!Uri.TryCreate(combined, UriKind.Absolute, out var uri))
        {
            throw new MaxioConfigurationException("Maxio:BaseUrl (or the derived API base URL) is not a valid absolute URL.");
        }

        return uri;
    }

    private string ResolveBaseUrl()
    {
        var options = _optionsMonitor.CurrentValue;
        if (!string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            return options.BaseUrl.Trim();
        }

        if (!string.IsNullOrWhiteSpace(options.Subdomain))
        {
            return $"https://{options.Subdomain.Trim()}.chargify.com";
        }

        throw new MaxioConfigurationException("Maxio:Subdomain (or Maxio:BaseUrl) is not configured.");
    }

    private string BuildBasicAuthValue()
    {
        var apiKey = _optionsMonitor.CurrentValue.ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new MaxioConfigurationException("Maxio:ApiKey is not configured.");
        }

        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{apiKey}:X"));
        return credentials;
    }

    private static bool IsTransient(HttpStatusCode statusCode)
    {
        return statusCode == HttpStatusCode.TooManyRequests ||
               statusCode == HttpStatusCode.InternalServerError ||
               statusCode == HttpStatusCode.BadGateway ||
               statusCode == HttpStatusCode.ServiceUnavailable ||
               statusCode == HttpStatusCode.GatewayTimeout;
    }

    private static TimeSpan GetRetryDelay(HttpResponseMessage response, int attempt)
    {
        if (response.Headers.RetryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
        {
            return delta > TimeSpan.FromSeconds(2) ? TimeSpan.FromSeconds(2) : delta;
        }

        if (response.Headers.RetryAfter?.Date is { } date)
        {
            var wait = date - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero)
            {
                return wait > TimeSpan.FromSeconds(2) ? TimeSpan.FromSeconds(2) : wait;
            }
        }

        return TimeSpan.FromMilliseconds(250 * Math.Pow(2, attempt));
    }

    private static async Task<T?> DeserializeAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(body))
        {
            return default;
        }

        return JsonSerializer.Deserialize<T>(body, JsonOptions);
    }

    private static async Task<MaxioApiException> CreateApiExceptionAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var errors = ExtractErrors(body);
        return new MaxioApiException(response.StatusCode, errors, body);
    }

    private static IReadOnlyList<string> ExtractErrors(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errorsElement))
            {
                if (errorsElement.ValueKind == JsonValueKind.Array)
                {
                    return errorsElement.EnumerateArray()
                        .Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() ?? string.Empty : e.ToString())
                        .Where(e => !string.IsNullOrWhiteSpace(e))
                        .ToList();
                }

                if (errorsElement.ValueKind == JsonValueKind.Object)
                {
                    return errorsElement.EnumerateObject()
                        .Select(p => $"{p.Name}: {p.Value}")
                        .ToList();
                }

                if (errorsElement.ValueKind == JsonValueKind.String)
                {
                    var message = errorsElement.GetString();
                    return string.IsNullOrWhiteSpace(message) ? Array.Empty<string>() : new[] { message };
                }
            }
        }
        catch (JsonException)
        {
            // Fall through to the generic error message below.
        }

        return Array.Empty<string>();
    }
}

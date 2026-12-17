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

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed class MaxioBillingClient : IMaxioBillingClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ILogger<MaxioBillingClient> _logger;

    public MaxioBillingClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioBillingClient> logger)
    {
        _httpClient = httpClient;
        _options = options;
        _logger = logger;
    }

    public async Task<IReadOnlyList<ProductFamilyDto>> GetProductFamiliesAsync(CancellationToken cancellationToken)
    {
        var (_, families) = await SendAsync<List<ProductFamilyEnvelope>>(
            HttpMethod.Get, "product_families.json", null, cancellationToken, false);
        return families?
            .Where(x => x.ProductFamily is not null)
            .Select(x => x.ProductFamily!)
            .ToList() ?? new List<ProductFamilyDto>();
    }

    public async Task<IReadOnlyList<ProductDto>> GetProductsForFamilyAsync(int productFamilyId, CancellationToken cancellationToken)
    {
        var (_, products) = await SendAsync<List<ProductEnvelope>>(
            HttpMethod.Get, $"product_families/{productFamilyId}/products.json?per_page=200", null, cancellationToken, false);
        return products?
            .Where(x => x.Product is not null)
            .Select(x => x.Product!)
            .ToList() ?? new List<ProductDto>();
    }

    public async Task<ProductDto?> GetProductByHandleAsync(string handle, CancellationToken cancellationToken)
    {
        var (found, product) = await SendAsync<ProductEnvelope>(
            HttpMethod.Get, $"products/handle/{Uri.EscapeDataString(handle)}.json", null, cancellationToken, true);
        return found ? product?.Product : null;
    }

    public async Task<CustomerDto?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var (found, customer) = await SendAsync<CustomerEnvelope>(
            HttpMethod.Get, $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", null, cancellationToken, true);
        return found ? customer?.Customer : null;
    }

    public async Task<CustomerDto> CreateCustomerAsync(CreateCustomerBody customer, CancellationToken cancellationToken)
    {
        var request = new CreateCustomerRequest { Customer = customer };
        var (_, response) = await SendAsync<CustomerEnvelope>(
            HttpMethod.Post, "customers.json", request, cancellationToken, false);
        return response?.Customer ?? throw new MaxioApiException(500, "Maxio did not return the created customer.");
    }

    public async Task<SubscriptionDto?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var (found, subscription) = await SendAsync<SubscriptionEnvelope>(
            HttpMethod.Get, $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", null, cancellationToken, true);
        return found ? subscription?.Subscription : null;
    }

    public async Task<SubscriptionDto> CreateSubscriptionAsync(CreateSubscriptionBody subscription, CancellationToken cancellationToken)
    {
        var request = new CreateSubscriptionRequest { Subscription = subscription };
        var (_, response) = await SendAsync<SubscriptionEnvelope>(
            HttpMethod.Post, "subscriptions.json", request, cancellationToken, false);
        return response?.Subscription ?? throw new MaxioApiException(500, "Maxio did not return the created subscription.");
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        var (_, subscriptions) = await SendAsync<List<SubscriptionEnvelope>>(
            HttpMethod.Get, $"customers/{customerId}/subscriptions.json", null, cancellationToken, false);
        return subscriptions?
            .Where(x => x.Subscription is not null)
            .Select(x => x.Subscription!)
            .ToList() ?? new List<SubscriptionDto>();
    }

    private async Task<(bool Found, T? Response)> SendAsync<T>(
        HttpMethod method,
        string relativePath,
        object? body,
        CancellationToken cancellationToken,
        bool allowNotFound)
    {
        var requestUri = $"{GetBaseUrl()}/{relativePath.TrimStart('/')}";
        using var request = new HttpRequestMessage(method, requestUri);

        var apiKey = GetApiKey();
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{apiKey}:x"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body, body.GetType(), JsonOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
            {
                return (false, default);
            }

            var message = ExtractErrorMessage(content, response.StatusCode);
            _logger.LogWarning(
                "Maxio API request {Method} {Path} failed with status {StatusCode}: {Message}",
                method, relativePath, (int)response.StatusCode, message);
            throw new MaxioApiException((int)response.StatusCode, message);
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            return (true, default);
        }

        try
        {
            return (true, JsonSerializer.Deserialize<T>(content, JsonOptions));
        }
        catch (JsonException ex)
        {
            throw new MaxioApiException((int)response.StatusCode, "Maxio returned an unexpected response.", ex);
        }
    }

    private string GetBaseUrl()
    {
        var options = _options.Value;
        if (!string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            var configuredBaseUrl = options.BaseUrl.Trim();
            if (!Uri.TryCreate(configuredBaseUrl, UriKind.Absolute, out _))
            {
                throw new MaxioConfigurationException("Maxio:BaseUrl must be an absolute URL.");
            }
            return configuredBaseUrl.TrimEnd('/');
        }

        if (string.IsNullOrWhiteSpace(options.Subdomain))
        {
            throw new MaxioConfigurationException("Maxio:Subdomain is not configured.");
        }

        var subdomain = options.Subdomain.Trim();
        if (!Uri.TryCreate($"https://{subdomain}.chargify.com", UriKind.Absolute, out _))
        {
            throw new MaxioConfigurationException("Maxio:Subdomain is not a valid site subdomain.");
        }

        return $"https://{subdomain}.chargify.com";
    }

    private string GetApiKey()
    {
        var apiKey = _options.Value.ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new MaxioConfigurationException("Maxio:ApiKey is not configured.");
        }
        return apiKey.Trim();
    }

    private static string ExtractErrorMessage(string content, HttpStatusCode statusCode)
    {
        if (!string.IsNullOrWhiteSpace(content))
        {
            try
            {
                using var document = JsonDocument.Parse(content);
                if (document.RootElement.TryGetProperty("errors", out var errors))
                {
                    if (errors.ValueKind == JsonValueKind.Array)
                    {
                        var messages = errors.EnumerateArray()
                            .Select(error => error.ValueKind == JsonValueKind.String ? error.GetString() : error.ToString())
                            .Where(message => !string.IsNullOrWhiteSpace(message))
                            .ToList();
                        if (messages.Count > 0)
                        {
                            return string.Join("; ", messages);
                        }
                    }
                    else if (errors.ValueKind == JsonValueKind.String)
                    {
                        var message = errors.GetString();
                        if (!string.IsNullOrWhiteSpace(message))
                        {
                            return message;
                        }
                    }
                    else
                    {
                        return errors.ToString();
                    }
                }
            }
            catch (JsonException)
            {
            }
        }

        return $"Maxio API returned {(int)statusCode} ({statusCode}).";
    }
}

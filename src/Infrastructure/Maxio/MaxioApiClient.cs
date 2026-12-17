using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioApiClient : IMaxioApiClient
{
    private const int ProductsPerPage = 200;
    private const int MaxProductPages = 100;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly ILogger<MaxioApiClient> _logger;

    public MaxioApiClient(
        HttpClient httpClient,
        IOptions<MaxioOptions> options,
        ILogger<MaxioApiClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;

        var maxioOptions = options.Value ?? new MaxioOptions();
        ValidateOptions(maxioOptions);

        _httpClient.BaseAddress = ResolveBaseUri(maxioOptions);
        _httpClient.Timeout = TimeSpan.FromSeconds(30);
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{maxioOptions.ApiKey.Trim()}:x")));
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task<IReadOnlyList<MaxioProduct>> GetProductsForProductFamilyAsync(
        string productFamilyHandle,
        CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();
        for (var page = 1; page <= MaxProductPages; page++)
        {
            var path = $"product_families/handle:{Uri.EscapeDataString(productFamilyHandle)}/products.json?page={page}&per_page={ProductsPerPage}";
            var batch = await SendAsync<List<MaxioProductResponse>>(HttpMethod.Get, path, null, cancellationToken)
                        ?? new List<MaxioProductResponse>();

            foreach (var item in batch)
            {
                if (item?.Product is not null)
                {
                    products.Add(item.Product);
                }
            }

            if (batch.Count < ProductsPerPage)
            {
                break;
            }
        }

        return products;
    }

    public async Task<MaxioProduct?> GetProductByHandleAsync(
        string productHandle,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(productHandle))
        {
            return null;
        }

        try
        {
            var path = $"products/handle/{Uri.EscapeDataString(productHandle.Trim())}.json";
            var response = await SendAsync<MaxioProductResponse>(HttpMethod.Get, path, null, cancellationToken);
            return response?.Product;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    public async Task<MaxioCustomer?> GetCustomerByReferenceAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
            var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Get, path, null, cancellationToken);
            return response?.Customer;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(
        MaxioCreateCustomer customer,
        CancellationToken cancellationToken)
    {
        var request = new MaxioCreateCustomerRequest { Customer = customer };
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Post, "customers.json", request, cancellationToken);
        return response?.Customer
               ?? throw new MaxioApiException(502, new[] { "The billing provider returned an empty customer response." });
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(
        int customerId,
        CancellationToken cancellationToken)
    {
        var path = $"customers/{customerId}/subscriptions.json";
        var response = await SendAsync<List<MaxioSubscriptionResponse>>(HttpMethod.Get, path, null, cancellationToken)
                       ?? new List<MaxioSubscriptionResponse>();

        return response
            .Where(item => item?.Subscription is not null)
            .Select(item => item.Subscription!)
            .ToList();
    }

    public async Task<MaxioSubscription?> LookupSubscriptionByReferenceAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        try
        {
            var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
            var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Get, path, null, cancellationToken);
            return response?.Subscription;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        MaxioCreateSubscription subscription,
        CancellationToken cancellationToken)
    {
        var request = new MaxioCreateSubscriptionRequest { Subscription = subscription };
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Post, "subscriptions.json", request, cancellationToken);
        return response?.Subscription
               ?? throw new MaxioApiException(502, new[] { "The billing provider returned an empty subscription response." });
    }

    private async Task<T?> SendAsync<T>(
        HttpMethod method,
        string path,
        object? body,
        CancellationToken cancellationToken) where T : class
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: JsonOptions);
        }

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingProviderException(
                "The billing provider request timed out.",
                upstreamStatusCode: 504,
                isTimeout: true,
                innerException: ex);
        }
        catch (HttpRequestException ex)
        {
            throw new BillingProviderException(
                "Unable to reach the billing provider.",
                innerException: ex);
        }

        using (response)
        {
            var content = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var errors = ParseErrors(content);
                if ((int)response.StatusCode == 404)
                {
                    _logger.LogDebug(
                        "Maxio API {Method} {Path} returned HTTP 404.",
                        method.Method,
                        SanitizePath(path));
                }
                else
                {
                    _logger.LogWarning(
                        "Maxio API {Method} {Path} returned HTTP {StatusCode} with {ErrorCount} error(s).",
                        method.Method,
                        SanitizePath(path),
                        (int)response.StatusCode,
                        errors.Count);
                }

                throw new MaxioApiException((int)response.StatusCode, errors, content);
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
                _logger.LogError(ex, "Failed to deserialize Maxio API response for {Method} {Path}.", method.Method, SanitizePath(path));
                throw new MaxioApiException(
                    502,
                    new[] { "The billing provider returned an unexpected response." },
                    content,
                    ex);
            }
        }
    }

    private static void ValidateOptions(MaxioOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new BillingConfigurationException("Maxio configuration is incomplete: Maxio:ApiKey is required.");
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            throw new BillingConfigurationException("Maxio configuration is incomplete: Maxio:ProductFamilyHandle is required.");
        }

        if (string.IsNullOrWhiteSpace(options.BaseUrl) && string.IsNullOrWhiteSpace(options.Subdomain))
        {
            throw new BillingConfigurationException("Maxio configuration is incomplete: Maxio:Subdomain or Maxio:BaseUrl is required.");
        }
    }

    private static Uri ResolveBaseUri(MaxioOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            var configuredBaseUrl = options.BaseUrl.Trim();
            if (!Uri.TryCreate(configuredBaseUrl, UriKind.Absolute, out var configuredUri)
                || (configuredUri.Scheme != Uri.UriSchemeHttp && configuredUri.Scheme != Uri.UriSchemeHttps))
            {
                throw new BillingConfigurationException("Maxio:BaseUrl must be an absolute HTTP or HTTPS URL.");
            }

            var basePath = configuredUri.GetLeftPart(UriPartial.Path);
            if (!basePath.EndsWith("/", StringComparison.Ordinal))
            {
                basePath += "/";
            }

            return new Uri(basePath, UriKind.Absolute);
        }

        var subdomain = options.Subdomain.Trim();
        if (!Regex.IsMatch(subdomain, "^[A-Za-z0-9-]+$"))
        {
            throw new BillingConfigurationException("Maxio:Subdomain contains invalid characters.");
        }

        return new Uri($"https://{subdomain}.chargify.com/", UriKind.Absolute);
    }

    private static string SanitizePath(string path)
    {
        var queryIndex = path.IndexOf('?');
        return queryIndex >= 0 ? path[..queryIndex] : path;
    }

    private static IReadOnlyList<string> ParseErrors(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(content);
            var root = document.RootElement;
            var errors = new List<string>();

            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("errors", out var errorsElement))
                {
                    ExtractErrors(errorsElement, errors);
                }

                if (root.TryGetProperty("error", out var errorElement))
                {
                    ExtractErrors(errorElement, errors);
                }
            }
            else
            {
                ExtractErrors(root, errors);
            }

            return errors
                .Where(error => !string.IsNullOrWhiteSpace(error))
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private static void ExtractErrors(JsonElement element, List<string> errors)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                var message = element.GetString();
                if (!string.IsNullOrWhiteSpace(message))
                {
                    errors.Add(message);
                }
                break;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    ExtractErrors(item, errors);
                }
                break;

            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    var start = errors.Count;
                    ExtractErrors(property.Value, errors);
                    for (var i = start; i < errors.Count; i++)
                    {
                        errors[i] = $"{property.Name}: {errors[i]}";
                    }
                }
                break;
        }
    }
}

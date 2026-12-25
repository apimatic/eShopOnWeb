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
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

internal sealed class MaxioAdvancedBillingClient : IMaxioAdvancedBillingClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly string _apiKey;
    private readonly string _productFamilyHandle;

    public MaxioAdvancedBillingClient(HttpClient httpClient, IOptions<MaxioOptions> options)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _apiKey = Required(_options.ApiKey, "Maxio:ApiKey");
        _productFamilyHandle = Required(_options.ProductFamilyHandle, "Maxio:ProductFamilyHandle");

        var baseUrl = string.IsNullOrWhiteSpace(_options.BaseUrl)
            ? GetSpecServerAddress(Required(_options.Subdomain, "Maxio:Subdomain"))
            : _options.BaseUrl;

        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var apiBaseAddress) ||
            (apiBaseAddress.Scheme != Uri.UriSchemeHttps && !apiBaseAddress.IsLoopback))
        {
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTPS URL (or loopback URL for local development).");
        }

        _httpClient.BaseAddress = apiBaseAddress;
    }

    public async Task<IReadOnlyList<MaxioProduct>> GetProductsAsync(CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();
        var familyHandle = Uri.EscapeDataString(_productFamilyHandle);

        for (var page = 1; page <= 100; page++)
        {
            var path = $"product_families/handle:{familyHandle}/products.json?page={page}&per_page=200";
            var result = await SendAsync<MaxioProductResponse[]>(HttpMethod.Get, path, null, cancellationToken);
            var pageProducts = result
                .Where(item => item.Product is not null)
                .Select(item => item.Product!)
                .ToArray();
            products.AddRange(pageProducts);

            if (pageProducts.Length < 200)
            {
                return products;
            }
        }

        throw new InvalidOperationException("Maxio returned more than 20,000 products for the configured product family.");
    }

    public async Task<string> GetSiteCurrencyAsync(CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSiteResponse>(HttpMethod.Get, "site.json", null, cancellationToken);
        return response.Site?.Currency ?? string.Empty;
    }

    public async Task<string> GetNoCardCollectionMethodAsync(CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSiteResponse>(HttpMethod.Get, "site.json", null, cancellationToken);
        return response.Site?.RelationshipInvoicingEnabled == true ? "remittance" : "invoice";
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Get, path, null, cancellationToken, allowNotFound: true);
        return response?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioCustomerResponse>(
            HttpMethod.Post,
            "customers.json",
            new MaxioCreateCustomerRequest { Customer = customer },
            cancellationToken);
        return response.Customer ?? throw new InvalidOperationException("Maxio returned a customer response without a customer.");
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Get, path, null, cancellationToken, allowNotFound: true);
        return response?.Subscription;
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        string productHandle,
        int customerId,
        string reference,
        string paymentCollectionMethod,
        CancellationToken cancellationToken)
    {
        var response = await SendAsync<MaxioSubscriptionResponse>(
            HttpMethod.Post,
            "subscriptions.json",
            new MaxioCreateSubscriptionRequest
            {
                Subscription = new MaxioCreateSubscription
                {
                    ProductHandle = productHandle,
                    CustomerId = customerId,
                    PaymentCollectionMethod = paymentCollectionMethod,
                    Reference = reference
                }
            },
            cancellationToken);
        return response.Subscription ?? throw new InvalidOperationException("Maxio returned a subscription response without a subscription.");
    }

    public async Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        var subscriptions = new List<MaxioSubscription>();
        for (var page = 1; page <= 100; page++)
        {
            var path = $"customers/{customerId}/subscriptions.json?page={page}&per_page=200";
            var result = await SendAsync<MaxioSubscriptionResponse[]>(HttpMethod.Get, path, null, cancellationToken);
            var pageSubscriptions = result
                .Where(item => item.Subscription is not null)
                .Select(item => item.Subscription!)
                .ToArray();
            subscriptions.AddRange(pageSubscriptions);
            if (pageSubscriptions.Length < 200)
            {
                return subscriptions;
            }
        }

        throw new InvalidOperationException("Maxio returned more than 20,000 subscriptions for one customer.");
    }

    private async Task<T> SendAsync<T>(
        HttpMethod method,
        string path,
        object? body,
        CancellationToken cancellationToken,
        bool allowNotFound = false)
    {
        using var request = new HttpRequestMessage(method, new Uri(
            $"{_httpClient.BaseAddress!.AbsoluteUri.TrimEnd('/')}/{path.TrimStart('/')}",
            UriKind.Absolute));
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_apiKey}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: JsonOptions);
        }

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
        {
            return default!;
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new MaxioApiException(response.StatusCode, path.Split('?', 2)[0], ReadErrors(errorBody));
        }

        return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
            ?? throw new InvalidOperationException("Maxio returned an empty response.");
    }

    private static string Required(string? value, string settingName) =>
        !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : throw new InvalidOperationException($"Maxio configuration value '{settingName}' is required.");

    private static string GetSpecServerAddress(string subdomain)
    {
        if (subdomain.Length > 63 || subdomain.Any(character =>
                !char.IsAsciiLetterOrDigit(character) && character != '-'))
        {
            throw new InvalidOperationException("Maxio:Subdomain must be a valid DNS subdomain label.");
        }

        var environment = Environment.GetEnvironmentVariable("MAXIO_ENVIRONMENT")?.Trim().ToUpperInvariant();
        var domain = environment switch
        {
            null or "" or "US" => "chargify.com",
            "EU" => "ebilling.maxio.com",
            _ => throw new InvalidOperationException("MAXIO_ENVIRONMENT must match a Maxio server environment in the OpenAPI specification.")
        };

        return $"https://{subdomain}.{domain}";
    }

    private static IReadOnlyList<string> ReadErrors(string responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var document = JsonDocument.Parse(responseBody);
            if (!document.RootElement.TryGetProperty("errors", out var errors))
            {
                return Array.Empty<string>();
            }

            var messages = new List<string>();
            if (errors.ValueKind == JsonValueKind.Array)
            {
                foreach (var error in errors.EnumerateArray())
                {
                    if (error.ValueKind == JsonValueKind.String && error.GetString() is { Length: > 0 } message)
                    {
                        messages.Add(message);
                    }
                }
            }
            else if (errors.ValueKind == JsonValueKind.Object)
            {
                foreach (var error in errors.EnumerateObject())
                {
                    if (error.Value.ValueKind == JsonValueKind.String && error.Value.GetString() is { Length: > 0 } message)
                    {
                        messages.Add($"{error.Name}: {message}");
                    }
                    else if (error.Value.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in error.Value.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } itemMessage)
                            {
                                messages.Add($"{error.Name}: {itemMessage}");
                            }
                        }
                    }
                }
            }

            return messages;
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }
}

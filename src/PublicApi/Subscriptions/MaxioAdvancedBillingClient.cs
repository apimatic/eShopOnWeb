using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioAdvancedBillingClient : IMaxioAdvancedBillingClient
{
    private const int ProductsPerPage = 100;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioSettings _settings;

    public MaxioAdvancedBillingClient(HttpClient httpClient, IOptions<MaxioSettings> settings)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (!string.IsNullOrWhiteSpace(_settings.ApiKey))
        {
            var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_settings.ApiKey}:x"));
            _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        }
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListPlansAsync(CancellationToken cancellationToken)
    {
        EnsureConfigured(requireProductFamily: true);
        var products = new List<MaxioProduct>();
        var family = Uri.EscapeDataString($"handle:{_settings.ProductFamilyHandle}");

        for (var page = 1; ; page++)
        {
            var response = await SendAsync<List<MaxioProductResponse>>(
                HttpMethod.Get,
                $"product_families/{family}/products.json?page={page}&per_page={ProductsPerPage}",
                null,
                cancellationToken);

            var pageProducts = (response ?? new List<MaxioProductResponse>())
                .Where(item => item.Product is not null)
                .Select(item => item.Product!)
                .Where(product => product.ArchivedAt is null &&
                                  string.Equals(product.ProductFamily?.Handle, _settings.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase))
                .ToList();

            products.AddRange(pageProducts);
            if ((response?.Count ?? 0) < ProductsPerPage)
            {
                return products;
            }
        }
    }

    public async Task<MaxioSite> ReadSiteAsync(CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var response = await SendAsync<MaxioSiteResponse>(HttpMethod.Get, "site.json", null, cancellationToken);
        return response?.Site ?? throw new MaxioApiException(502, "Maxio returned an empty site response.");
    }

    public async Task<MaxioCustomer?> ReadCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Get, path, null, cancellationToken, notFoundAsNull: true);
        return response?.Customer;
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var body = new CreateCustomerRequest
        {
            Customer = new CreateCustomerAttributes
            {
                FirstName = customer.FirstName,
                LastName = customer.LastName,
                Email = customer.Email,
                Reference = customer.Reference
            }
        };

        var response = await SendAsync<MaxioCustomerResponse>(HttpMethod.Post, "customers.json", body, cancellationToken);
        return response?.Customer ?? throw new MaxioApiException(502, "Maxio returned an empty customer response.");
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var response = await SendAsync<List<MaxioSubscriptionResponse>>(
            HttpMethod.Get,
            $"customers/{customerId}/subscriptions.json",
            null,
            cancellationToken);
        return (response ?? new List<MaxioSubscriptionResponse>())
            .Where(item => item.Subscription is not null)
            .Select(item => item.Subscription!)
            .ToList();
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        string productHandle,
        int customerId,
        string subscriptionReference,
        CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var body = new CreateSubscriptionRequest
        {
            Subscription = new CreateSubscriptionAttributes
            {
                ProductHandle = productHandle,
                CustomerId = customerId,
                PaymentCollectionMethod = "remittance",
                Reference = subscriptionReference
            }
        };

        var response = await SendAsync<MaxioSubscriptionResponse>(HttpMethod.Post, "subscriptions.json", body, cancellationToken);
        return response?.Subscription ?? throw new MaxioApiException(502, "Maxio returned an empty subscription response.");
    }

    private async Task<T?> SendAsync<T>(
        HttpMethod method,
        string path,
        object? body,
        CancellationToken cancellationToken,
        bool notFoundAsNull = false)
    {
        var uri = new Uri($"{GetBaseUrl().TrimEnd('/')}/{path.TrimStart('/')}", UriKind.Absolute);
        using var request = new HttpRequestMessage(method, uri);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: JsonOptions);
        }

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (notFoundAsNull && response.StatusCode == HttpStatusCode.NotFound)
        {
            return default;
        }

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new MaxioApiException((int)response.StatusCode, ExtractErrorMessage(errorBody));
        }

        return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken);
    }

    private string GetBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(_settings.BaseUrl))
        {
            if (!Uri.TryCreate(_settings.BaseUrl, UriKind.Absolute, out _))
            {
                throw new InvalidOperationException("Maxio:BaseUrl must be an absolute URL.");
            }

            return _settings.BaseUrl;
        }

        var subdomain = _settings.Subdomain;
        var region = Environment.GetEnvironmentVariable("MAXIO_ENVIRONMENT")?.Trim().ToUpperInvariant() ?? "US";
        return region switch
        {
            "US" => $"https://{subdomain}.chargify.com",
            "EU" => $"https://{subdomain}.ebilling.maxio.com",
            _ => throw new InvalidOperationException("MAXIO_ENVIRONMENT must be US or EU, as defined by the Maxio OpenAPI server configuration.")
        };
    }

    private void EnsureConfigured(bool requireProductFamily = false)
    {
        if (string.IsNullOrWhiteSpace(_settings.ApiKey))
        {
            throw new InvalidOperationException("Maxio:ApiKey is not configured.");
        }

        if (string.IsNullOrWhiteSpace(_settings.Subdomain) && string.IsNullOrWhiteSpace(_settings.BaseUrl))
        {
            throw new InvalidOperationException("Maxio:Subdomain or Maxio:BaseUrl must be configured.");
        }

        if (requireProductFamily && string.IsNullOrWhiteSpace(_settings.ProductFamilyHandle))
        {
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is not configured.");
        }

        _ = GetBaseUrl();
    }

    private static string ExtractErrorMessage(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("errors", out var errors))
            {
                if (errors.ValueKind == JsonValueKind.Array)
                {
                    return string.Join(" ", errors.EnumerateArray().Select(error => error.ToString()));
                }

                if (errors.ValueKind == JsonValueKind.Object)
                {
                    return string.Join(" ", errors.EnumerateObject().Select(error => $"{error.Name}: {error.Value}"));
                }

                return errors.ToString();
            }
        }
        catch (JsonException)
        {
            // Maxio's OpenAPI error responses use JSON; keep malformed bodies out of the API response.
        }

        return "Maxio rejected the request.";
    }

    private sealed class CreateCustomerRequest
    {
        [JsonPropertyName("customer")]
        public CreateCustomerAttributes Customer { get; init; } = new();
    }

    private sealed class CreateCustomerAttributes
    {
        [JsonPropertyName("first_name")]
        public string FirstName { get; init; } = string.Empty;

        [JsonPropertyName("last_name")]
        public string LastName { get; init; } = string.Empty;

        [JsonPropertyName("email")]
        public string Email { get; init; } = string.Empty;

        [JsonPropertyName("reference")]
        public string Reference { get; init; } = string.Empty;
    }

    private sealed class CreateSubscriptionRequest
    {
        [JsonPropertyName("subscription")]
        public CreateSubscriptionAttributes Subscription { get; init; } = new();
    }

    private sealed class CreateSubscriptionAttributes
    {
        [JsonPropertyName("product_handle")]
        public string ProductHandle { get; init; } = string.Empty;

        [JsonPropertyName("customer_id")]
        public int CustomerId { get; init; }

        [JsonPropertyName("payment_collection_method")]
        public string PaymentCollectionMethod { get; init; } = string.Empty;

        [JsonPropertyName("reference")]
        public string Reference { get; init; } = string.Empty;
    }

    private sealed class MaxioProductResponse
    {
        [JsonPropertyName("product")]
        public MaxioProduct? Product { get; init; }
    }

    private sealed class MaxioCustomerResponse
    {
        [JsonPropertyName("customer")]
        public MaxioCustomer? Customer { get; init; }
    }

    private sealed class MaxioSubscriptionResponse
    {
        [JsonPropertyName("subscription")]
        public MaxioSubscription? Subscription { get; init; }
    }

    private sealed class MaxioSiteResponse
    {
        [JsonPropertyName("site")]
        public MaxioSite? Site { get; init; }
    }
}

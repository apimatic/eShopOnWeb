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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioBillingClient
{
    private const int PageSize = 200;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingClient> _logger;

    public MaxioBillingClient(
        HttpClient httpClient,
        IOptions<MaxioOptions> options,
        ILogger<MaxioBillingClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();
        var familyHandle = Uri.EscapeDataString(_options.ProductFamilyHandle ?? string.Empty);

        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{familyHandle}/products.json?page={page}&per_page={PageSize}";
            var result = await GetRequiredAsync<List<MaxioProductListItem>>(path, "list product family plans", cancellationToken);
            products.AddRange(result.Select(item => item.Product));

            if (result.Count < PageSize)
            {
                return products;
            }
        }
    }

    public async Task<string> GetSiteCurrencyAsync(CancellationToken cancellationToken)
    {
        var result = await GetRequiredAsync<MaxioSiteResponse>("site.json", "read site currency", cancellationToken);
        if (string.IsNullOrWhiteSpace(result.Site.Currency))
        {
            throw new InvalidOperationException("The Maxio site response did not include a currency.");
        }

        return result.Site.Currency;
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var result = await GetOptionalAsync<MaxioCustomerResponse>(path, "find customer", cancellationToken);
        return result?.Customer;
    }

    public Task<MaxioCustomerResponse> CreateCustomerAsync(
        string firstName,
        string lastName,
        string email,
        string reference,
        string uniquenessToken,
        CancellationToken cancellationToken)
    {
        var request = new CreateCustomerEnvelope
        {
            Customer = new CreateCustomer
            {
                FirstName = firstName,
                LastName = lastName,
                Email = email,
                Reference = reference
            },
            UniquenessToken = uniquenessToken
        };

        return PostAsync<CreateCustomerEnvelope, MaxioCustomerResponse>(
            "customers.json", request, "create customer", cancellationToken);
    }

    public async Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var result = await GetOptionalAsync<MaxioSubscriptionResponse>(path, "find subscription", cancellationToken);
        return result?.Subscription;
    }

    public Task<MaxioSubscriptionResponse> CreateSubscriptionAsync(
        string productHandle,
        string customerReference,
        string subscriptionReference,
        string uniquenessToken,
        CancellationToken cancellationToken)
    {
        var request = new CreateSubscriptionEnvelope
        {
            Subscription = new CreateSubscription
            {
                ProductHandle = productHandle,
                CustomerReference = customerReference,
                Reference = subscriptionReference,
                PaymentCollectionMethod = "remittance"
            },
            UniquenessToken = uniquenessToken
        };

        return PostAsync<CreateSubscriptionEnvelope, MaxioSubscriptionResponse>(
            "subscriptions.json", request, "create subscription", cancellationToken);
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var subscriptions = new List<MaxioSubscription>();

        for (var page = 1; ; page++)
        {
            var path = $"customers/{customerId}/subscriptions.json?page={page}&per_page={PageSize}";
            var result = await GetRequiredAsync<List<MaxioSubscriptionListItem>>(path, "list customer subscriptions", cancellationToken);
            subscriptions.AddRange(result.Select(item => item.Subscription));

            if (result.Count < PageSize)
            {
                return subscriptions;
            }
        }
    }

    private async Task<T> GetRequiredAsync<T>(string path, string operation, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, path, body: null, operation, cancellationToken);
        return await ReadResponseAsync<T>(response, operation, cancellationToken);
    }

    private async Task<T?> GetOptionalAsync<T>(string path, string operation, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, path, body: null, operation, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return default;
        }

        EnsureSuccess(response, operation);
        return await ReadResponseAsync<T>(response, operation, cancellationToken);
    }

    private async Task<TResponse> PostAsync<TRequest, TResponse>(
        string path,
        TRequest body,
        string operation,
        CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Post, path, body, operation, cancellationToken);
        EnsureSuccess(response, operation);
        return await ReadResponseAsync<TResponse>(response, operation, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string path,
        object? body,
        string operation,
        CancellationToken cancellationToken)
    {
        _options.Validate();

        using var request = new HttpRequestMessage(method, BuildUri(path));
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:X"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (body != null)
        {
            request.Content = JsonContent.Create(body, options: JsonOptions);
        }

        try
        {
            var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound)
            {
                _logger.LogWarning("Maxio Billing API operation {Operation} returned HTTP {StatusCode}.", operation, (int)response.StatusCode);
            }

            return response;
        }
        catch (HttpRequestException exception)
        {
            _logger.LogWarning(exception, "Maxio Billing API operation {Operation} could not reach the service.", operation);
            throw new MaxioTransportException(operation);
        }
        catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(exception, "Maxio Billing API operation {Operation} timed out.", operation);
            throw new MaxioTransportException(operation);
        }
    }

    private Uri BuildUri(string path)
    {
        var baseUrl = string.IsNullOrWhiteSpace(_options.BaseUrl)
            ? $"https://{_options.Subdomain}.chargify.com/"
            : _options.BaseUrl;

        var normalizedBase = baseUrl!.EndsWith("/", StringComparison.Ordinal) ? baseUrl : baseUrl + "/";
        return new Uri(new Uri(normalizedBase, UriKind.Absolute), path.TrimStart('/'));
    }

    private static async Task<T> ReadResponseAsync<T>(HttpResponseMessage response, string operation, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var result = await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken);
            if (result == null)
            {
                throw new MaxioApiException(operation, HttpStatusCode.BadGateway);
            }

            return result;
        }
        catch (JsonException)
        {
            throw new MaxioApiException(operation, HttpStatusCode.BadGateway);
        }
    }

    private static void EnsureSuccess(HttpResponseMessage response, string operation)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new MaxioApiException(operation, response.StatusCode);
        }
    }

    private sealed class CreateCustomerEnvelope
    {
        [JsonPropertyName("customer")]
        public CreateCustomer Customer { get; set; } = new();

        [JsonPropertyName("uniqueness_token")]
        public string UniquenessToken { get; set; } = string.Empty;
    }

    private sealed class CreateCustomer
    {
        [JsonPropertyName("first_name")]
        public string FirstName { get; set; } = string.Empty;

        [JsonPropertyName("last_name")]
        public string LastName { get; set; } = string.Empty;

        [JsonPropertyName("email")]
        public string Email { get; set; } = string.Empty;

        [JsonPropertyName("reference")]
        public string Reference { get; set; } = string.Empty;
    }

    private sealed class CreateSubscriptionEnvelope
    {
        [JsonPropertyName("subscription")]
        public CreateSubscription Subscription { get; set; } = new();

        [JsonPropertyName("uniqueness_token")]
        public string UniquenessToken { get; set; } = string.Empty;
    }

    private sealed class CreateSubscription
    {
        [JsonPropertyName("product_handle")]
        public string ProductHandle { get; set; } = string.Empty;

        [JsonPropertyName("customer_reference")]
        public string CustomerReference { get; set; } = string.Empty;

        [JsonPropertyName("reference")]
        public string Reference { get; set; } = string.Empty;

        [JsonPropertyName("payment_collection_method")]
        public string PaymentCollectionMethod { get; set; } = string.Empty;
    }
}

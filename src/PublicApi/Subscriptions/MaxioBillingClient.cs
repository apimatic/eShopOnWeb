using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioBillingClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly string _baseUrl;
    private readonly ILogger<MaxioBillingClient> _logger;

    public MaxioBillingClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioBillingClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
        var settings = options.Value;
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            throw new InvalidOperationException("Maxio:ApiKey is required to use subscription billing.");
        }

        _baseUrl = settings.ResolveBaseUrl();
        if (!Uri.TryCreate(_baseUrl, UriKind.Absolute, out var baseUri) || baseUri.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTPS URL.");
        }

        _httpClient.BaseAddress = baseUri;
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{settings.ApiKey}:x"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }

    public async Task<IReadOnlyList<MaxioProductFamily>> ListProductFamiliesAsync(CancellationToken cancellationToken)
    {
        var families = await GetAsync<List<MaxioProductFamilyEnvelope>>("product_families.json", cancellationToken);
        return Unwrap(families, envelope => envelope.ProductFamily);
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(int productFamilyId, int page, int pageSize, CancellationToken cancellationToken)
    {
        var path = $"product_families/{productFamilyId}/products.json?page={page}&per_page={pageSize}&include_archived=false";
        var products = await GetAsync<List<MaxioProductEnvelope>>(path, cancellationToken);
        return Unwrap(products, envelope => envelope.Product);
    }

    public Task<MaxioSiteEnvelope> GetSiteAsync(CancellationToken cancellationToken) =>
        GetAsync<MaxioSiteEnvelope>("site.json", cancellationToken);

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        try
        {
            var envelope = await GetAsync<MaxioCustomerEnvelope>(path, cancellationToken);
            return envelope.Customer;
        }
        catch (MaxioApiException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerCreateRequest request, CancellationToken cancellationToken)
    {
        var envelope = await PostAsync<MaxioCustomerEnvelope>("customers.json", new MaxioCustomerCreateEnvelope { Customer = request }, cancellationToken);
        return envelope.Customer ?? throw new InvalidOperationException("Maxio returned a customer response without a customer.");
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken)
    {
        var envelopes = await GetAsync<List<MaxioSubscriptionEnvelope>>($"customers/{customerId}/subscriptions.json", cancellationToken);
        return Unwrap(envelopes, envelope => envelope.Subscription);
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionCreateRequest request, CancellationToken cancellationToken)
    {
        var envelope = await PostAsync<MaxioSubscriptionEnvelope>("subscriptions.json", new MaxioSubscriptionCreateEnvelope { Subscription = request }, cancellationToken);
        return envelope.Subscription ?? throw new InvalidOperationException("Maxio returned a subscription response without a subscription.");
    }

    public async Task<MaxioSubscription> GetSubscriptionAsync(int subscriptionId, CancellationToken cancellationToken)
    {
        var envelope = await GetAsync<MaxioSubscriptionEnvelope>($"subscriptions/{subscriptionId}.json", cancellationToken);
        return envelope.Subscription ?? throw new InvalidOperationException("Maxio returned a subscription response without a subscription.");
    }

    private async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync(BuildRequestUri(path), HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        return await ReadResponseAsync<T>(response, cancellationToken);
    }

    private async Task<T> PostAsync<T>(string path, object body, CancellationToken cancellationToken)
    {
        using var content = JsonContent.Create(body, options: JsonOptions);
        using var response = await _httpClient.PostAsync(BuildRequestUri(path), content, cancellationToken);
        return await ReadResponseAsync<T>(response, cancellationToken);
    }

    private async Task<T> ReadResponseAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Maxio Billing API returned HTTP {StatusCode}.", (int)response.StatusCode);
            throw new MaxioApiException(response.StatusCode);
        }

        var result = await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken);
        return result ?? throw new InvalidOperationException("Maxio returned an empty JSON response.");
    }

    private Uri BuildRequestUri(string path)
    {
        return new Uri($"{_baseUrl.TrimEnd('/')}/{path.TrimStart('/')}", UriKind.Absolute);
    }

    private static IReadOnlyList<T> Unwrap<TEnvelope, T>(IReadOnlyCollection<TEnvelope> envelopes, Func<TEnvelope, T?> selector)
        where T : class
    {
        var results = new List<T>(envelopes.Count);
        foreach (var envelope in envelopes)
        {
            var value = selector(envelope);
            if (value is not null)
            {
                results.Add(value);
            }
        }

        return results;
    }
}

public sealed class MaxioProductFamilyEnvelope { public MaxioProductFamily? ProductFamily { get; set; } }
public sealed class MaxioProductEnvelope { public MaxioProduct? Product { get; set; } }
public sealed class MaxioCustomerEnvelope { public MaxioCustomer? Customer { get; set; } }
public sealed class MaxioSubscriptionEnvelope { public MaxioSubscription? Subscription { get; set; } }
public sealed class MaxioSiteEnvelope { public MaxioSite? Site { get; set; } }
public sealed class MaxioCustomerCreateEnvelope { public MaxioCustomerCreateRequest Customer { get; set; } = new(); }
public sealed class MaxioSubscriptionCreateEnvelope { public MaxioSubscriptionCreateRequest Subscription { get; set; } = new(); }

public sealed class MaxioProductFamily
{
    public int Id { get; set; }
    public string Handle { get; set; } = string.Empty;
}

public sealed class MaxioProduct
{
    public int Id { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
    public DateTimeOffset? ArchivedAt { get; set; }
    public bool RequireCreditCard { get; set; }
    public MaxioProductFamily? ProductFamily { get; set; }
}

public sealed class MaxioCustomer
{
    public int Id { get; set; }
    public string? Reference { get; set; }
}

public sealed class MaxioCustomerCreateRequest
{
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
}

public sealed class MaxioSubscriptionCreateRequest
{
    public string ProductHandle { get; set; } = string.Empty;
    public string CustomerReference { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public string PaymentCollectionMethod { get; set; } = string.Empty;
}

public sealed class MaxioSite
{
    public string Currency { get; set; } = string.Empty;
    public bool Test { get; set; }
    public bool RelationshipInvoicingEnabled { get; set; }
}

public sealed class MaxioSubscription
{
    public int Id { get; set; }
    public string State { get; set; } = string.Empty;
    public string? Reference { get; set; }
    public long ProductPriceInCents { get; set; }
    public string? CurrentPeriodEndsAt { get; set; }
    public string? NextAssessmentAt { get; set; }
    public MaxioProduct? Product { get; set; }
}

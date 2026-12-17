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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Subscriptions;

public class MaxioClient : IMaxioClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;

        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new InvalidOperationException("Maxio API key is not configured. Set Maxio:ApiKey (or MAXIO_API_KEY).");
        }

        var baseUrl = !string.IsNullOrWhiteSpace(_options.BaseUrl)
            ? _options.BaseUrl!.Trim()
            : BuildBaseUrlFromSubdomain(_options.Subdomain);

        if (string.IsNullOrWhiteSpace(baseUrl) || baseUrl == "https://.chargify.com")
        {
            throw new InvalidOperationException("Maxio base URL is not configured. Set Maxio:BaseUrl or Maxio:Subdomain (or MAXIO_SITE_SUBDOMAIN).");
        }

        if (!baseUrl.EndsWith("/", StringComparison.Ordinal))
        {
            baseUrl += "/";
        }

        _httpClient.BaseAddress = new Uri(baseUrl, UriKind.Absolute);
        _httpClient.Timeout = TimeSpan.FromSeconds(30);
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey}:x"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new InvalidOperationException("Maxio product family handle is not configured. Set Maxio:ProductFamilyHandle (or MAXIO_DEFAULT_PRODUCT_FAMILY).");
        }

        var path = $"product_families/handle:{Uri.EscapeDataString(_options.ProductFamilyHandle)}/products.json";
        var products = await GetListAsync<ProductEnvelope>(path, cancellationToken).ConfigureAwait(false);

        return products
            .Select(p => p.Product)
            .Where(p => p is not null && p.ArchivedAt is null && !string.IsNullOrWhiteSpace(p.Handle))
            .Select(p => new SubscriptionPlan
            {
                Id = p!.Id,
                Handle = p.Handle!,
                Name = p.Name ?? string.Empty,
                Description = p.Description,
                PriceInCents = p.PriceInCents,
                Interval = p.Interval,
                IntervalUnit = p.IntervalUnit,
                RequireCreditCard = p.RequireCreditCard,
                Taxable = p.Taxable,
                ProductPricePointName = p.ProductPricePointName,
                ProductFamilyHandle = p.ProductFamily?.Handle ?? _options.ProductFamilyHandle
            })
            .OrderBy(p => p.PriceInCents)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await GetOrDefaultOnNotFoundAsync<CustomerEnvelope>(path, cancellationToken).ConfigureAwait(false);
        return response?.Customer is null ? null : MapCustomer(response.Customer);
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(SubscriptionCustomer customer, CancellationToken cancellationToken = default)
    {
        var request = new CreateCustomerRequest
        {
            Customer = new CreateCustomerData
            {
                FirstName = customer.FirstName,
                LastName = customer.LastName,
                Email = customer.Email,
                Reference = customer.Reference
            }
        };

        var response = await SendJsonAsync<CreateCustomerRequest, CustomerEnvelope>(
            HttpMethod.Post, "customers.json", request, cancellationToken).ConfigureAwait(false);

        if (response?.Customer is null)
        {
            throw new MaxioApiException(502, "Maxio returned an empty customer response.");
        }

        return MapCustomer(response.Customer);
    }

    public async Task<CustomerSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var path = $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var response = await GetOrDefaultOnNotFoundAsync<SubscriptionEnvelope>(path, cancellationToken).ConfigureAwait(false);
        return response?.Subscription is null ? null : MapSubscription(response.Subscription);
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, string productHandle, string reference, CancellationToken cancellationToken = default)
    {
        var request = new CreateSubscriptionRequest
        {
            Subscription = new CreateSubscriptionData
            {
                ProductHandle = productHandle,
                CustomerId = customerId,
                Reference = reference,
                PaymentCollectionMethod = "remittance"
            }
        };

        var response = await SendJsonAsync<CreateSubscriptionRequest, SubscriptionEnvelope>(
            HttpMethod.Post, "subscriptions.json", request, cancellationToken).ConfigureAwait(false);

        if (response?.Subscription is null)
        {
            throw new MaxioApiException(502, "Maxio returned an empty subscription response.");
        }

        return MapSubscription(response.Subscription);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> GetCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default)
    {
        var path = $"customers/{customerId}/subscriptions.json";
        var subscriptions = await GetListAsync<SubscriptionEnvelope>(path, cancellationToken).ConfigureAwait(false);
        return subscriptions
            .Select(s => s.Subscription)
            .Where(s => s is not null)
            .Select(s => MapSubscription(s!))
            .ToList();
    }

    private async Task<List<T>> GetListAsync<T>(string path, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        EnsureSuccess(response, body, path);

        if (string.IsNullOrWhiteSpace(body))
        {
            return new List<T>();
        }

        return JsonSerializer.Deserialize<List<T>>(body, JsonOptions) ?? new List<T>();
    }

    private async Task<T?> GetOrDefaultOnNotFoundAsync<T>(string path, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return default;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        EnsureSuccess(response, body, path);

        if (string.IsNullOrWhiteSpace(body))
        {
            return default;
        }

        return JsonSerializer.Deserialize<T>(body, JsonOptions);
    }

    private async Task<TResponse?> SendJsonAsync<TRequest, TResponse>(
        HttpMethod method,
        string path,
        TRequest payload,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json")
        };

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        EnsureSuccess(response, body, path);

        if (string.IsNullOrWhiteSpace(body))
        {
            return default;
        }

        return JsonSerializer.Deserialize<TResponse>(body, JsonOptions);
    }

    private void EnsureSuccess(HttpResponseMessage response, string body, string path)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var statusCode = (int)response.StatusCode;
        var truncatedBody = body.Length > 2000 ? body.Substring(0, 2000) : body;
        _logger.LogWarning(
            "Maxio request {Method} {Path} failed with status {StatusCode}. Response: {ResponseBody}",
            response.RequestMessage?.Method, path, statusCode, truncatedBody);
        throw new MaxioApiException(statusCode, $"Maxio API request failed with status {statusCode}.", body);
    }

    private static string BuildBaseUrlFromSubdomain(string subdomain)
    {
        var environment = Environment.GetEnvironmentVariable("MAXIO_ENVIRONMENT");
        var domain = string.Equals(environment, "EU", StringComparison.OrdinalIgnoreCase)
            ? "ebilling.maxio.com"
            : "chargify.com";
        return $"https://{subdomain}.{domain}";
    }

    private static MaxioCustomer MapCustomer(MaxioCustomerDto customer) => new()
    {
        Id = customer.Id,
        Reference = customer.Reference ?? string.Empty,
        Email = customer.Email ?? string.Empty,
        FirstName = customer.FirstName ?? string.Empty,
        LastName = customer.LastName ?? string.Empty
    };

    private static CustomerSubscription MapSubscription(MaxioSubscriptionDto subscription) => new()
    {
        Id = subscription.Id,
        State = subscription.State ?? string.Empty,
        Reference = subscription.Reference,
        CustomerId = subscription.Customer?.Id,
        CustomerReference = subscription.Customer?.Reference,
        ProductHandle = subscription.Product?.Handle,
        ProductName = subscription.Product?.Name,
        PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0,
        Interval = subscription.Product?.Interval,
        IntervalUnit = subscription.Product?.IntervalUnit,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        NextAssessmentAt = subscription.NextAssessmentAt,
        NextBillingDate = subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt,
        CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
        ActivatedAt = subscription.ActivatedAt,
        CreatedAt = subscription.CreatedAt,
        PaymentCollectionMethod = subscription.PaymentCollectionMethod
    };

    private sealed class CustomerEnvelope
    {
        public MaxioCustomerDto? Customer { get; set; }
    }

    private sealed class MaxioCustomerDto
    {
        public int Id { get; set; }
        public string? Reference { get; set; }
        public string? Email { get; set; }
        public string? FirstName { get; set; }
        public string? LastName { get; set; }
    }

    private sealed class CreateCustomerRequest
    {
        public CreateCustomerData Customer { get; set; } = new();
    }

    private sealed class CreateCustomerData
    {
        public string FirstName { get; set; } = string.Empty;
        public string LastName { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string Reference { get; set; } = string.Empty;
    }

    private sealed class ProductEnvelope
    {
        public MaxioProductDto? Product { get; set; }
    }

    private sealed class MaxioProductDto
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public string? Handle { get; set; }
        public string? Description { get; set; }
        public long PriceInCents { get; set; }
        public int Interval { get; set; }
        public string? IntervalUnit { get; set; }
        public DateTimeOffset? ArchivedAt { get; set; }
        public bool RequireCreditCard { get; set; }
        public bool Taxable { get; set; }
        public string? ProductPricePointName { get; set; }
        public MaxioProductFamilyDto? ProductFamily { get; set; }
    }

    private sealed class MaxioProductFamilyDto
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public string? Handle { get; set; }
    }

    private sealed class SubscriptionEnvelope
    {
        public MaxioSubscriptionDto? Subscription { get; set; }
    }

    private sealed class MaxioSubscriptionDto
    {
        public int Id { get; set; }
        public string? State { get; set; }
        public string? Reference { get; set; }
        public long? ProductPriceInCents { get; set; }
        public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
        public DateTimeOffset? NextAssessmentAt { get; set; }
        public DateTimeOffset? CurrentPeriodStartedAt { get; set; }
        public DateTimeOffset? ActivatedAt { get; set; }
        public DateTimeOffset? CreatedAt { get; set; }
        public string? PaymentCollectionMethod { get; set; }
        public MaxioSubscriptionCustomerDto? Customer { get; set; }
        public MaxioProductDto? Product { get; set; }
    }

    private sealed class MaxioSubscriptionCustomerDto
    {
        public int Id { get; set; }
        public string? Reference { get; set; }
    }

    private sealed class CreateSubscriptionRequest
    {
        public CreateSubscriptionData Subscription { get; set; } = new();
    }

    private sealed class CreateSubscriptionData
    {
        public string ProductHandle { get; set; } = string.Empty;
        public int CustomerId { get; set; }
        public string Reference { get; set; } = string.Empty;
        public string PaymentCollectionMethod { get; set; } = string.Empty;
    }
}

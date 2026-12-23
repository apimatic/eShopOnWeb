using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioBillingService : ISubscriptionBillingService
{
    private const int PageSize = 200;
    private static readonly SemaphoreSlim[] EnrollmentGates =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _httpClient;
    private readonly AppIdentityDbContext _identityDbContext;
    private readonly MaxioOptions _options;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingService> _logger;
    private readonly string _baseUrl;

    public MaxioBillingService(
        HttpClient httpClient,
        AppIdentityDbContext identityDbContext,
        IOptions<MaxioOptions> options,
        IMemoryCache cache,
        ILogger<MaxioBillingService> logger)
    {
        _httpClient = httpClient;
        _identityDbContext = identityDbContext;
        _options = options.Value;
        _cache = cache;
        _logger = logger;
        ValidateOptions();

        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:x"));
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _baseUrl = _options.BaseUrl!;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var cacheKey = $"maxio-plans:{_options.Subdomain}:{_options.ProductFamilyHandle}";
        var plans = await _cache.GetOrCreateAsync(cacheKey, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(2);
            return await LoadPlansAsync(cancellationToken);
        });

        return plans ?? Array.Empty<SubscriptionPlan>();
    }

    public async Task<SubscriptionEnrollment> SubscribeAsync(
        SubscriptionCustomer customer,
        string planHandle,
        CancellationToken cancellationToken)
    {
        var plan = (await GetPlansAsync(cancellationToken))
            .FirstOrDefault(candidate => string.Equals(candidate.Handle, planHandle, StringComparison.Ordinal));
        if (plan is null)
        {
            throw new SubscriptionPlanNotFoundException();
        }

        var gate = EnrollmentGates[(StringComparer.Ordinal.GetHashCode(customer.UserId) & int.MaxValue) % EnrollmentGates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            await using var transaction = _identityDbContext.Database.IsRelational()
                ? await _identityDbContext.Database.BeginTransactionAsync(cancellationToken)
                : null;

            if (transaction is not null)
            {
                // Take a database row lock so separate PublicApi instances serialize enrollment for one user.
                var lockedRows = await _identityDbContext.Users
                    .Where(identityUser => identityUser.Id == customer.UserId)
                    .ExecuteUpdateAsync(
                        update => update.SetProperty(identityUser => identityUser.SecurityStamp, identityUser => identityUser.SecurityStamp),
                        cancellationToken);
                if (lockedRows != 1)
                {
                    throw new InvalidOperationException("The authenticated eShop user could not be locked for subscription enrollment.");
                }
            }

            var maxioCustomer = await FindOrCreateCustomerAsync(customer, cancellationToken);
            var subscriptionReference = BuildSubscriptionReference(customer.UserId, plan.Handle);
            var existing = await FindSubscriptionsByReferenceAsync(
                maxioCustomer.Id,
                subscriptionReference,
                cancellationToken);

            var current = existing
                .Where(item => IsCurrent(item.State))
                .OrderByDescending(item => item.CreatedAt)
                .FirstOrDefault();

            if (current is not null)
            {
                var existingEnrollment = new SubscriptionEnrollment(
                    ToBillingSubscription(current, plan, await GetCurrencyAsync(cancellationToken)),
                    false);
                if (transaction is not null)
                {
                    await transaction.CommitAsync(cancellationToken);
                }

                return existingEnrollment;
            }

            var request = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = plan.Handle,
                    CustomerId = maxioCustomer.Id,
                    PaymentCollectionMethod = await GetPaymentCollectionMethodAsync(cancellationToken),
                    Reference = subscriptionReference
                }
            };

            SubscriptionResponse response;
            try
            {
                response = await PostAsync<SubscriptionResponse>("subscriptions.json", request, "create subscription", cancellationToken);
            }
            catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                // A retry after a successful remote create must recover the subscription rather than create another.
                var recovered = await FindSubscriptionsByReferenceAsync(maxioCustomer.Id, subscriptionReference, cancellationToken);
                var recoveredCurrent = recovered.Where(item => IsCurrent(item.State)).OrderByDescending(item => item.CreatedAt).FirstOrDefault();
                if (recoveredCurrent is not null)
                {
                    var recoveredEnrollment = new SubscriptionEnrollment(
                        ToBillingSubscription(recoveredCurrent, plan, await GetCurrencyAsync(cancellationToken)),
                        false);
                    if (transaction is not null)
                    {
                        await transaction.CommitAsync(cancellationToken);
                    }

                    return recoveredEnrollment;
                }

                throw;
            }

            var created = response.Subscription ?? throw new MaxioApiException("create subscription returned an empty response");
            var enrollment = new SubscriptionEnrollment(
                ToBillingSubscription(created, plan, await GetCurrencyAsync(cancellationToken)),
                true);
            if (transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken);
            }

            return enrollment;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<BillingSubscription>> GetSubscriptionsAsync(
        string userId,
        CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(BuildCustomerReference(userId), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<BillingSubscription>();
        }

        var maxioSubscriptions = await ListSubscriptionsAsync(customer.Id, null, cancellationToken);
        var currency = await GetCurrencyAsync(cancellationToken);
        return maxioSubscriptions
            .Where(item => item.Subscription is not null)
            .Select(item => ToBillingSubscription(item.Subscription!, null, currency))
            .OrderByDescending(item => item.CreatedAt)
            .ToArray();
    }

    private async Task<IReadOnlyList<SubscriptionPlan>> LoadPlansAsync(CancellationToken cancellationToken)
    {
        var families = await GetAsync<List<ProductFamilyResponse>>("product_families.json", "list product families", cancellationToken);
        var matches = families
            .Where(item => item.ProductFamily is not null
                && string.Equals(item.ProductFamily.Handle, _options.ProductFamilyHandle, StringComparison.Ordinal))
            .Select(item => item.ProductFamily!)
            .ToArray();

        if (matches.Length != 1 || matches[0].ArchivedAt is not null)
        {
            throw new MaxioConfigurationException("The configured Maxio product family was not found or is archived.");
        }

        var products = await ListProductsAsync(matches[0].Id, cancellationToken);
        var currency = await GetCurrencyAsync(cancellationToken);
        return products
            .Where(product => product.ArchivedAt is null
                && !string.IsNullOrWhiteSpace(product.Handle)
                && !product.RequireCreditCard)
            .Select(product => new SubscriptionPlan(
                product.Handle!,
                product.Name ?? product.Handle!,
                product.PriceInCents,
                currency,
                product.Interval,
                product.IntervalUnit ?? "month"))
            .OrderBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private async Task<IReadOnlyList<Product>> ListProductsAsync(long familyId, CancellationToken cancellationToken)
    {
        var results = new List<Product>();
        for (var page = 1; ; page++)
        {
            var path = $"product_families/{familyId.ToString(CultureInfo.InvariantCulture)}/products.json?page={page}&per_page={PageSize}";
            var batch = await GetAsync<List<ProductResponse>>(path, "list product family plans", cancellationToken);
            results.AddRange(batch.Where(item => item.Product is not null).Select(item => item.Product!));
            if (batch.Count < PageSize)
            {
                return results;
            }
        }
    }

    private async Task<Site> GetSiteAsync(CancellationToken cancellationToken)
    {
        var site = await _cache.GetOrCreateAsync($"maxio-site:{_options.Subdomain}", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10);
            var response = await GetAsync<SiteResponse>("site.json", "read site", cancellationToken);
            var site = response.Site;
            if (site is null)
            {
                return null;
            }

            if (_options.RequireSandbox && !site.Test)
            {
                throw new MaxioConfigurationException("Development and test environments require a Maxio sandbox site.");
            }

            return site;
        });

        return site ?? throw new MaxioApiException("read site returned an empty response");
    }

    private async Task<string> GetCurrencyAsync(CancellationToken cancellationToken)
    {
        return (await GetSiteAsync(cancellationToken)).Currency ?? string.Empty;
    }

    private async Task<string> GetPaymentCollectionMethodAsync(CancellationToken cancellationToken)
    {
        var site = await GetSiteAsync(cancellationToken);
        return site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
    }

    private async Task<MaxioCustomer> FindOrCreateCustomerAsync(
        SubscriptionCustomer customer,
        CancellationToken cancellationToken)
    {
        var reference = BuildCustomerReference(customer.UserId);
        var existing = await FindCustomerAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var request = new CreateCustomerRequest
        {
            Customer = new CreateCustomer
            {
                FirstName = customer.FirstName,
                LastName = customer.LastName,
                Email = customer.Email,
                Reference = reference
            }
        };

        try
        {
            var response = await PostAsync<CustomerResponse>("customers.json", request, "create customer", cancellationToken);
            return response.Customer ?? throw new MaxioApiException("create customer returned an empty response");
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            // Recover a concurrent create if Maxio rejected the duplicate customer reference.
            var recovered = await FindCustomerAsync(reference, cancellationToken);
            if (recovered is not null)
            {
                return recovered;
            }

            throw;
        }
    }

    private async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        for (var page = 1; ; page++)
        {
            var query = $"customers.json?q={Uri.EscapeDataString(reference)}&page={page}&per_page={PageSize}";
            var customers = await GetAsync<List<CustomerResponse>>(query, "find customer", cancellationToken);
            var match = customers
                .Select(item => item.Customer)
                .FirstOrDefault(item => item is not null && string.Equals(item.Reference, reference, StringComparison.Ordinal));
            if (match is not null)
            {
                return match;
            }

            if (customers.Count < PageSize)
            {
                return null;
            }
        }
    }

    private async Task<IReadOnlyList<MaxioSubscription>> FindSubscriptionsByReferenceAsync(
        long customerId,
        string reference,
        CancellationToken cancellationToken)
    {
        var query = $"subscriptions.json?customer_id={customerId.ToString(CultureInfo.InvariantCulture)}"
            + $"&q={Uri.EscapeDataString(reference)}&q_scope=subscription_reference&page=1&per_page={PageSize}";
        var results = await GetAsync<List<SubscriptionResponse>>(query, "find subscription", cancellationToken);
        return results
            .Where(item => item.Subscription is not null
                && item.Subscription.Customer?.Id == customerId
                && string.Equals(item.Subscription.Reference, reference, StringComparison.Ordinal))
            .Select(item => item.Subscription!)
            .ToArray();
    }

    private async Task<IReadOnlyList<SubscriptionResponse>> ListSubscriptionsAsync(
        long customerId,
        string? reference,
        CancellationToken cancellationToken)
    {
        var subscriptions = new List<SubscriptionResponse>();
        for (var page = 1; ; page++)
        {
            var query = $"subscriptions.json?customer_id={customerId.ToString(CultureInfo.InvariantCulture)}"
                + (reference is null ? string.Empty : $"&q={Uri.EscapeDataString(reference)}&q_scope=subscription_reference")
                + $"&page={page}&per_page={PageSize}";
            var batch = await GetAsync<List<SubscriptionResponse>>(query, "list customer subscriptions", cancellationToken);
            subscriptions.AddRange(batch);
            if (batch.Count < PageSize)
            {
                return subscriptions;
            }
        }
    }

    private async Task<T> GetAsync<T>(string path, string operation, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, BuildUri(path));
        return await SendAsync<T>(request, operation, cancellationToken);
    }

    private async Task<T> PostAsync<T>(string path, object body, string operation, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, BuildUri(path))
        {
            Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json")
        };
        return await SendAsync<T>(request, operation, cancellationToken);
    }

    private async Task<T> SendAsync<T>(HttpRequestMessage request, string operation, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning("Maxio {Operation} request could not reach the service.", operation);
            throw new MaxioApiException(operation, null, ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio {Operation} request timed out.", operation);
            throw new MaxioApiException(operation, null, ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
                var errors = ReadErrorMessages(errorBody);
                _logger.LogWarning(
                    "Maxio {Operation} request returned HTTP {StatusCode}. Maxio errors: {Errors}",
                    operation,
                    (int)response.StatusCode,
                    string.Join("; ", errors));
                throw new MaxioApiException(operation, response.StatusCode, errors: errors);
            }

            try
            {
                return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
                    ?? throw new MaxioApiException($"{operation} returned an empty response");
            }
            catch (JsonException ex)
            {
                _logger.LogWarning("Maxio {Operation} response did not match the expected contract.", operation);
                throw new MaxioApiException($"{operation} returned an invalid response", response.StatusCode, ex);
            }
        }
    }

    private Uri BuildUri(string path)
    {
        return new Uri($"{_baseUrl.TrimEnd('/')}/{path.TrimStart('/')}", UriKind.Absolute);
    }

    private void ValidateOptions()
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new MaxioConfigurationException("Maxio:ApiKey is required.");
        }

        if (string.IsNullOrWhiteSpace(_options.Subdomain))
        {
            throw new MaxioConfigurationException("Maxio:Subdomain is required.");
        }

        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new MaxioConfigurationException("Maxio:ProductFamilyHandle is required.");
        }

        if (string.IsNullOrWhiteSpace(_options.BaseUrl)
            || !Uri.TryCreate(_options.BaseUrl, UriKind.Absolute, out var baseUri)
            || baseUri.Scheme != Uri.UriSchemeHttps)
        {
            throw new MaxioConfigurationException("Maxio:BaseUrl must be an absolute HTTPS URL.");
        }
    }

    private static bool IsCurrent(string? state)
    {
        return state is not ("canceled" or "expired" or "failed_to_create" or "trial_ended");
    }

    private static string BuildCustomerReference(string userId) => $"eshop-user:{userId}";

    private static string BuildSubscriptionReference(string userId, string planHandle) => $"eshop-subscription:{userId}:{planHandle}";

    private static BillingSubscription ToBillingSubscription(
        MaxioSubscription subscription,
        SubscriptionPlan? fallbackPlan,
        string currency)
    {
        return new BillingSubscription(
            subscription.Id,
            subscription.Product?.Handle ?? fallbackPlan?.Handle ?? string.Empty,
            subscription.Product?.Name ?? fallbackPlan?.Name ?? string.Empty,
            subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? fallbackPlan?.PriceInCents ?? 0,
            currency,
            subscription.Product?.Interval ?? fallbackPlan?.Interval ?? 1,
            subscription.Product?.IntervalUnit ?? fallbackPlan?.IntervalUnit ?? "month",
            subscription.State ?? "unknown",
            subscription.CurrentPeriodEndsAt,
            subscription.CreatedAt);
    }

    private static IReadOnlyList<string> ReadErrorMessages(string responseBody)
    {
        try
        {
            using var document = JsonDocument.Parse(responseBody);
            if (!document.RootElement.TryGetProperty("errors", out var errors))
            {
                return Array.Empty<string>();
            }

            if (errors.ValueKind == JsonValueKind.Array)
            {
                return errors.EnumerateArray()
                    .Where(error => error.ValueKind == JsonValueKind.String)
                    .Select(error => error.GetString()!)
                    .ToArray();
            }

            if (errors.ValueKind == JsonValueKind.Object
                && errors.TryGetProperty("customer", out var customerError)
                && customerError.ValueKind == JsonValueKind.String)
            {
                return new[] { $"customer: {customerError.GetString()}" };
            }

            return Array.Empty<string>();
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private sealed class CreateCustomerRequest
    {
        [JsonPropertyName("customer")]
        public CreateCustomer Customer { get; set; } = new();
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

    private sealed class CreateSubscriptionRequest
    {
        [JsonPropertyName("subscription")]
        public CreateSubscription Subscription { get; set; } = new();
    }

    private sealed class CreateSubscription
    {
        [JsonPropertyName("product_handle")]
        public string ProductHandle { get; set; } = string.Empty;

        [JsonPropertyName("customer_id")]
        public long CustomerId { get; set; }

        [JsonPropertyName("payment_collection_method")]
        public string PaymentCollectionMethod { get; set; } = string.Empty;

        [JsonPropertyName("reference")]
        public string Reference { get; set; } = string.Empty;
    }

    private sealed class ProductFamilyResponse
    {
        [JsonPropertyName("product_family")]
        public ProductFamily? ProductFamily { get; set; }
    }

    private sealed class ProductFamily
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("handle")]
        public string? Handle { get; set; }

        [JsonPropertyName("archived_at")]
        public DateTimeOffset? ArchivedAt { get; set; }
    }

    private sealed class ProductResponse
    {
        [JsonPropertyName("product")]
        public Product? Product { get; set; }
    }

    private sealed class Product
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("handle")]
        public string? Handle { get; set; }

        [JsonPropertyName("price_in_cents")]
        public long PriceInCents { get; set; }

        [JsonPropertyName("interval")]
        public int Interval { get; set; }

        [JsonPropertyName("interval_unit")]
        public string? IntervalUnit { get; set; }

        [JsonPropertyName("require_credit_card")]
        public bool RequireCreditCard { get; set; }

        [JsonPropertyName("archived_at")]
        public DateTimeOffset? ArchivedAt { get; set; }
    }

    private sealed class CustomerResponse
    {
        [JsonPropertyName("customer")]
        public MaxioCustomer? Customer { get; set; }
    }

    private sealed class MaxioCustomer
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("reference")]
        public string? Reference { get; set; }
    }

    private sealed class SiteResponse
    {
        [JsonPropertyName("site")]
        public Site? Site { get; set; }
    }

    private sealed class Site
    {
        [JsonPropertyName("currency")]
        public string? Currency { get; set; }

        [JsonPropertyName("relationship_invoicing_enabled")]
        public bool RelationshipInvoicingEnabled { get; set; }

        [JsonPropertyName("test")]
        public bool Test { get; set; }
    }

    private sealed class SubscriptionResponse
    {
        [JsonPropertyName("subscription")]
        public MaxioSubscription? Subscription { get; set; }
    }

    private sealed class MaxioSubscription
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("reference")]
        public string? Reference { get; set; }

        [JsonPropertyName("state")]
        public string? State { get; set; }

        [JsonPropertyName("product_price_in_cents")]
        public long? ProductPriceInCents { get; set; }

        [JsonPropertyName("current_period_ends_at")]
        public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

        [JsonPropertyName("created_at")]
        public DateTimeOffset CreatedAt { get; set; }

        [JsonPropertyName("customer")]
        public MaxioCustomer? Customer { get; set; }

        [JsonPropertyName("product")]
        public Product? Product { get; set; }
    }
}

public sealed class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException() : base("The requested subscription plan is not available.")
    {
    }
}

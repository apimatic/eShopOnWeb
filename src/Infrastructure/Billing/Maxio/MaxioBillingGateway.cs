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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public class MaxioBillingGateway : IBillingGateway
{
    private const int PageSize = 200; // The maximum Maxio allows.
    private const string SiteCacheKey = "Maxio.Site";
    private static readonly TimeSpan SiteCacheDuration = TimeSpan.FromMinutes(10);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    // End-of-life states a subscription does not come back from by itself. Any other state, including ones
    // Maxio may add, counts as current so that a shopper is never enrolled twice.
    private static readonly HashSet<string> EndedStates = new() { "canceled", "expired", "failed_to_create", "trial_ended" };

    // Maxio keeps reporting an assessment date for these, although nothing will be billed.
    private static readonly HashSet<string> NonBillingStates = new(EndedStates) { "on_hold", "suspended" };

    private readonly HttpClient _httpClient;
    private readonly MaxioSettings _settings;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient httpClient, IOptions<MaxioSettings> settings, IMemoryCache cache, ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _cache = cache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var site = await GetSiteAsync(cancellationToken);
        var products = await GetAllPagesAsync<MaxioProductResponse>(
            $"/product_families/handle:{Uri.EscapeDataString(_settings.ProductFamilyHandle!)}/products.json", cancellationToken);

        return products
            .Select(p => p.Product)
            // Without a handle a product cannot be addressed reliably, as ids are not stable.
            .Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
            .Select(p => new SubscriptionPlan
            {
                Handle = p.Handle!,
                Name = p.Name ?? p.Handle!,
                Description = p.Description,
                Price = FromCents(p.PriceInCents),
                Currency = site.Currency,
                BillingInterval = p.Interval ?? 1,
                BillingIntervalUnit = p.IntervalUnit ?? "month",
                SetupFee = FromCents(p.InitialChargeInCents),
                TrialInterval = p.TrialInterval,
                TrialIntervalUnit = p.TrialInterval is null ? null : p.TrialIntervalUnit,
                RequiresPaymentMethod = p.RequireCreditCard ?? false
            })
            .OrderBy(p => p.Price)
            .ToList();
    }

    public async Task<long?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await FindAsync<MaxioCustomerResponse>(
            $"/customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return response?.Customer.Id;
    }

    public async Task<long> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default)
    {
        var body = new MaxioCreateCustomerRequest(
            new MaxioCreateCustomer(customer.FirstName, customer.LastName, customer.Email, customer.Reference));
        var response = await PostAsync<MaxioCustomerResponse>("/customers.json", body, cancellationToken);
        return response.Customer.Id;
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var subscriptions = await GetAllPagesAsync<MaxioSubscriptionResponse>($"/customers/{customerId}/subscriptions.json", cancellationToken);
        return subscriptions.Select(s => Map(s.Subscription)).ToList();
    }

    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await FindAsync<MaxioSubscriptionResponse>(
            $"/subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return response is null ? null : Map(response.Subscription);
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference, CancellationToken cancellationToken = default)
    {
        var site = await GetSiteAsync(cancellationToken);

        // No card is captured, so the subscription is invoiced; "automatic" would be refused for lack of a
        // payment method. The name of the method depends on the site's invoicing architecture.
        var collectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";

        var body = new MaxioCreateSubscriptionRequest(
            new MaxioCreateSubscription(customerId, planHandle, collectionMethod, reference));
        var response = await PostAsync<MaxioSubscriptionResponse>("/subscriptions.json", body, cancellationToken);
        return Map(response.Subscription);
    }

    private async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(SiteCacheKey, out MaxioSite? site) && site is not null)
        {
            return site;
        }

        site = (await GetAsync<MaxioSiteResponse>("/site.json", cancellationToken)).Site;
        return _cache.Set(SiteCacheKey, site, SiteCacheDuration);
    }

    private static CustomerSubscription Map(MaxioSubscription subscription)
    {
        var cancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false;
        var willBeBilled = !cancelAtEndOfPeriod && !NonBillingStates.Contains(subscription.State);

        return new CustomerSubscription
        {
            Id = subscription.Id,
            Reference = subscription.Reference,
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name,
            // The subscribed price; the product's current price may have changed since.
            Price = FromCents(subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents),
            Currency = subscription.Currency,
            BillingInterval = subscription.Product?.Interval,
            BillingIntervalUnit = subscription.Product?.IntervalUnit,
            State = subscription.State,
            IsPending = subscription.State == "pending",
            IsCurrent = !EndedStates.Contains(subscription.State),
            NextBillingAt = willBeBilled ? subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt : null,
            CancelAtEndOfPeriod = cancelAtEndOfPeriod,
            CreatedAt = subscription.CreatedAt
        };
    }

    private static decimal FromCents(long? cents) => (cents ?? 0) / 100m;

    private async Task<List<T>> GetAllPagesAsync<T>(string path, CancellationToken cancellationToken)
    {
        var items = new List<T>();
        for (var page = 1; ; page++)
        {
            var batch = await GetAsync<List<T>>($"{path}?page={page}&per_page={PageSize}", cancellationToken);
            items.AddRange(batch);
            if (batch.Count < PageSize)
            {
                return items;
            }
        }
    }

    private async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class =>
        await FindAsync<T>(path, cancellationToken)
            ?? throw Unavailable(HttpMethod.Get, path, "404 Not Found; check the Maxio settings");

    private async Task<T?> FindAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        using var response = await SendAsync(HttpMethod.Get, path, body: null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        return await ReadAsync<T>(response, path, cancellationToken);
    }

    private async Task<T> PostAsync<T>(string path, object body, CancellationToken cancellationToken) where T : class
    {
        using var response = await SendAsync(HttpMethod.Post, path, body, cancellationToken);
        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            var errors = await ReadErrorsAsync(response, cancellationToken);
            _logger.LogWarning("Maxio rejected POST {Path}: {Errors}", path, errors);

            var isReferenceTaken = errors.Any(e =>
                e.StartsWith("Reference:", StringComparison.OrdinalIgnoreCase) && e.Contains("taken", StringComparison.OrdinalIgnoreCase));
            throw new BillingRejectedException(
                errors.Count > 0 ? string.Join(" ", errors) : "The billing provider rejected the request", isReferenceTaken);
        }
        return await ReadAsync<T>(response, path, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, _settings.GetBaseAddress().TrimEnd('/') + path);
        // Basic authentication with the API key as user name; Maxio ignores the password.
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_settings.ApiKey}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: JsonOptions);
        }

        try
        {
            return await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw Unavailable(method, path, "no response", ex);
        }
    }

    private async Task<T> ReadAsync<T>(HttpResponseMessage response, string path, CancellationToken cancellationToken) where T : class
    {
        var method = response.RequestMessage?.Method ?? HttpMethod.Get;
        if (!response.IsSuccessStatusCode)
        {
            var errors = await ReadErrorsAsync(response, cancellationToken);
            throw Unavailable(method, path, $"{(int)response.StatusCode} {response.StatusCode} {string.Join(" ", errors)}".TrimEnd());
        }

        try
        {
            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
                ?? throw Unavailable(method, path, "empty response body");
        }
        catch (JsonException ex)
        {
            throw Unavailable(method, path, "unexpected response body", ex);
        }
    }

    private static async Task<IReadOnlyList<string>> ReadErrorsAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var body = await response.Content.ReadFromJsonAsync<MaxioErrorResponse>(JsonOptions, cancellationToken);
            return body?.Errors ?? new List<string>();
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return Array.Empty<string>(); // Not every error has the usual JSON body, e.g. 401 is plain text.
        }
    }

    private BillingUnavailableException Unavailable(HttpMethod method, string path, string reason, Exception? innerException = null)
    {
        _logger.LogError(innerException, "Maxio request {Method} {Path} failed: {Reason}", method, path, reason);
        return new BillingUnavailableException($"Maxio request {method} {path} failed: {reason}", innerException);
    }
}

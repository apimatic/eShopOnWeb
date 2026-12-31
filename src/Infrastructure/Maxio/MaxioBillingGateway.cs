using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Maxio Advanced Billing implementation of the billing gateway.
/// </summary>
public class MaxioBillingGateway : ISubscriptionBillingGateway
{
    private const int MaxAttempts = 3;
    private const int PageSize = 200; // the API's maximum
    private const string PlansCacheKey = "maxio-plans";
    private const string SiteCacheKey = "maxio-site";
    private static readonly TimeSpan _plansCacheDuration = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan _siteCacheDuration = TimeSpan.FromMinutes(30);

    private readonly HttpClient _httpClient;
    private readonly IMemoryCache _cache;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient httpClient, IMemoryCache cache, IOptions<MaxioSettings> settings, ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _cache = cache;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        if (_cache.TryGetValue(PlansCacheKey, out IReadOnlyList<SubscriptionPlan>? cached))
        {
            return cached!;
        }

        var site = await GetSiteAsync(cancellationToken);
        var family = Uri.EscapeDataString(_settings.ProductFamilyHandle!);
        var products = new List<ProductResponse>();
        for (var page = 1; ; page++)
        {
            var batch = await GetAsync<List<ProductResponse>>(
                "list plans", $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}", cancellationToken)
                ?? throw new BillingUnavailableException($"Maxio has no product family with handle '{_settings.ProductFamilyHandle}'.");
            products.AddRange(batch);
            if (batch.Count < PageSize)
            {
                break;
            }
        }

        // Products without a handle can't be addressed in a stable way, so they are not offered.
        var plans = products
            .Select(p => p.Product)
            .Where(p => !string.IsNullOrEmpty(p?.Handle) && p.ArchivedAt is null)
            .Select(p => new SubscriptionPlan
            {
                Handle = p!.Handle!,
                Name = p.Name ?? p.Handle!,
                Description = p.Description,
                PriceInCents = p.PriceInCents ?? 0,
                Currency = site.Currency,
                Interval = p.Interval ?? 1,
                IntervalUnit = p.IntervalUnit,
                RequiresPaymentMethod = p.RequireCreditCard ?? false
            })
            .OrderBy(p => p.PriceInCents)
            .ToList();

        return _cache.Set<IReadOnlyList<SubscriptionPlan>>(PlansCacheKey, plans, _plansCacheDuration);
    }

    public async Task<long?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await GetAsync<CustomerResponse>(
            "find customer", $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return response is null ? null : Required(response.Customer).Id;
    }

    public async Task<long> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        // Maxio requires both names, but eShopOnWeb accounts don't have any.
        var firstName = subscriber.UserName.Split('@')[0];
        var request = new CreateCustomerRequest(new NewMaxioCustomer(
            FirstName: firstName.Length > 0 ? firstName : subscriber.UserName,
            LastName: "eShopOnWeb",
            subscriber.Email,
            subscriber.BillingReference));

        var response = await PostAsync<CustomerResponse>("create customer", "customers.json", request, cancellationToken);
        return Required(response.Customer).Id;
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var response = await GetAsync<List<SubscriptionResponse>>(
            "list customer subscriptions", $"customers/{customerId}/subscriptions.json", cancellationToken);
        return (response ?? new List<SubscriptionResponse>()).Select(s => ToSubscription(Required(s.Subscription))).ToList();
    }

    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await GetAsync<SubscriptionResponse>(
            "find subscription", $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return response is null ? null : ToSubscription(Required(response.Subscription));
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference, CancellationToken cancellationToken = default)
    {
        // No card is captured, so the subscription has to be invoiced: with "automatic" collection Maxio
        // refuses a signup that has a balance due but no payment method on file. Sites still on the legacy
        // statements architecture call the same thing "invoice".
        var site = await GetSiteAsync(cancellationToken);
        var collectionMethod = site.RelationshipInvoicingEnabled == false ? "invoice" : "remittance";

        var request = new CreateSubscriptionRequest(new NewMaxioSubscription(customerId, planHandle, reference, collectionMethod));
        var response = await PostAsync<SubscriptionResponse>("create subscription", "subscriptions.json", request, cancellationToken);
        return ToSubscription(Required(response.Subscription));
    }

    private async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(SiteCacheKey, out MaxioSite? cached))
        {
            return cached!;
        }

        var response = await GetAsync<SiteResponse>("read site", "site.json", cancellationToken);
        return _cache.Set(SiteCacheKey, Required(response?.Site), _siteCacheDuration);
    }

    private static CustomerSubscription ToSubscription(MaxioSubscription subscription) => new()
    {
        Id = subscription.Id,
        Reference = subscription.Reference,
        State = Required(subscription.State),
        PlanHandle = subscription.Product?.Handle,
        PlanName = subscription.Product?.Name,
        // The subscribed price, which can differ from what the plan costs today.
        PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0,
        Currency = subscription.Currency,
        Interval = subscription.Product?.Interval,
        IntervalUnit = subscription.Product?.IntervalUnit,
        CreatedAt = subscription.CreatedAt?.ToUniversalTime(),
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt?.ToUniversalTime(),
        NextAssessmentAt = subscription.NextAssessmentAt?.ToUniversalTime(),
        CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false
    };

    private static T Required<T>(T? value) where T : class =>
        value ?? throw new BillingUnavailableException($"Maxio's response is missing the expected {typeof(T).Name}.");

    /// <returns>The deserialized response, or null when Maxio answers 404.</returns>
    private async Task<T?> GetAsync<T>(string operation, string path, CancellationToken cancellationToken) where T : class
    {
        using var response = await SendAsync(operation, HttpMethod.Get, path, null, cancellationToken);
        return response.StatusCode == HttpStatusCode.NotFound ? null : await ReadAsync<T>(operation, response, cancellationToken);
    }

    private async Task<T> PostAsync<T>(string operation, string path, object body, CancellationToken cancellationToken) where T : class
    {
        using var response = await SendAsync(operation, HttpMethod.Post, path, body, cancellationToken);
        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            _logger.LogWarning("Maxio refused to {Operation}: {Errors}", operation, await ReadErrorsAsync(response, cancellationToken));
            throw new BillingRejectedException("The billing provider did not accept the request.");
        }

        return await ReadAsync<T>(operation, response, cancellationToken);
    }

    /// <remarks>
    /// Transient failures are retried for POST too. That is safe only because every POST made here carries a
    /// unique reference: if the first try did get through, the repetition is refused instead of duplicated.
    /// </remarks>
    private async Task<HttpResponseMessage> SendAsync(string operation, HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            string failure;
            Exception? exception = null;
            try
            {
                using var request = new HttpRequestMessage(method, path);
                if (body is not null)
                {
                    request.Content = JsonContent.Create(body, body.GetType(), options: MaxioJson.Options);
                }

                var response = await _httpClient.SendAsync(request, cancellationToken);
                if ((int)response.StatusCode < 500)
                {
                    return response;
                }

                failure = $"HTTP {(int)response.StatusCode}";
                response.Dispose();
            }
            catch (HttpRequestException ex)
            {
                (failure, exception) = ("connection failure", ex);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                (failure, exception) = ("timeout", ex);
            }

            if (attempt == MaxAttempts)
            {
                throw new BillingUnavailableException($"Maxio could not {operation} after {attempt} attempts: {failure}.", exception);
            }

            _logger.LogWarning("Attempt {Attempt} to {Operation} in Maxio failed ({Failure}), retrying.", attempt, operation, failure);
            await Task.Delay(TimeSpan.FromMilliseconds((250 << (attempt - 1)) + Random.Shared.Next(100)), cancellationToken);
        }
    }

    private static async Task<T> ReadAsync<T>(string operation, HttpResponseMessage response, CancellationToken cancellationToken) where T : class
    {
        if (!response.IsSuccessStatusCode)
        {
            // Notably 401 (wrong API key) and 429, which Maxio asks to back off from for minutes rather than retry.
            throw new BillingUnavailableException($"Maxio could not {operation}: HTTP {(int)response.StatusCode}.");
        }

        try
        {
            return Required(await response.Content.ReadFromJsonAsync<T>(MaxioJson.Options, cancellationToken));
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new BillingUnavailableException($"Maxio's response to '{operation}' is not the expected JSON.", ex);
        }
    }

    private static async Task<string> ReadErrorsAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return content.Length <= 1000 ? content : content[..1000];
    }
}

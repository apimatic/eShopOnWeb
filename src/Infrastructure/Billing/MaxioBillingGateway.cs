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
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// <see cref="IBillingGateway"/> on top of the Maxio Advanced Billing REST API.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const string PlansCacheKey = "maxio-subscription-plans";
    private const int PageSize = 200; // the maximum Maxio allows
    private const int MaxReadAttempts = 3;

    // Shoppers have no card on file here. Under "automatic" collection Maxio refuses such a signup if the plan costs
    // anything; under "remittance" it issues an invoice instead of charging a card.
    private const string PaymentCollectionMethod = "remittance";

    private static readonly TimeSpan _plansCacheDuration = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan _readTimeout = TimeSpan.FromSeconds(20);

    // Maxio itself gives up on a request after 120 seconds. Outlasting that means we normally learn a write's outcome.
    private static readonly TimeSpan _writeTimeout = TimeSpan.FromSeconds(130);

    // Maxio allows 4 concurrent calls per site; beyond that it queues and eventually answers 429.
    private static readonly SemaphoreSlim _concurrency = new(4, 4);

    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _httpClient;
    private readonly IOptions<MaxioSettings> _options;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient httpClient,
        IOptions<MaxioSettings> options,
        IMemoryCache cache,
        ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _options = options;
        _cache = cache;
        _logger = logger;
    }

    private MaxioSettings Settings
    {
        get
        {
            try
            {
                return _options.Value;
            }
            catch (OptionsValidationException ex)
            {
                _logger.LogError("Subscription billing is not configured: {Failures}", ex.Message);
                throw new BillingUnavailableException("Maxio is not configured.", ex);
            }
        }
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        if (_cache.TryGetValue(PlansCacheKey, out IReadOnlyList<SubscriptionPlan>? cached)) return cached!;

        var products = await ListProductsAsync(cancellationToken);
        var currency = await GetSiteCurrencyAsync(cancellationToken);

        // Handles are optional in Maxio, but a plan without one cannot be subscribed to.
        IReadOnlyList<SubscriptionPlan> plans = products
            .Where(p => !string.IsNullOrEmpty(p.Handle))
            .Select(p => new SubscriptionPlan(p.Handle!, p.Name ?? p.Handle!, p.Description, FromCents(p.PriceInCents),
                currency, p.Interval, p.IntervalUnit ?? "month", p.RequireCreditCard ?? false))
            .OrderBy(p => p.Price)
            .ToList();

        // Don't hold on to an incomplete answer.
        if (currency is not null) _cache.Set(PlansCacheKey, plans, _plansCacheDuration);
        return plans;
    }

    private async Task<List<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken)
    {
        var family = Settings.ProductFamilyHandle!;
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var batch = await GetAsync<List<ProductResponse>>(
                $"product_families/handle:{Uri.EscapeDataString(family)}/products.json?page={page}&per_page={PageSize}",
                cancellationToken);
            if (batch is null)
            {
                _logger.LogError("Maxio has no product family with handle {ProductFamilyHandle}", family);
                throw new BillingUnavailableException($"Maxio product family '{family}' does not exist.");
            }

            products.AddRange(batch.Select(p => p.Product));
            if (batch.Count < PageSize) return products;
        }
    }

    // Products carry no currency of their own. Not knowing it shouldn't stop anyone from seeing the plans.
    private async Task<string?> GetSiteCurrencyAsync(CancellationToken cancellationToken)
    {
        try
        {
            return (await GetAsync<SiteResponse>("site.json", cancellationToken))?.Site?.Currency;
        }
        catch (BillingUnavailableException ex)
        {
            _logger.LogWarning(ex, "Could not read the Maxio site currency");
            return null;
        }
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await GetAsync<CustomerResponse>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return response is null ? null : new BillingCustomer(response.Customer.Id, reference);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(string reference, Subscriber subscriber)
    {
        // Maxio requires a first and last name, which the shop does not ask its users for.
        var customer = new NewCustomer(subscriber.Email.Split('@')[0], "(eShopOnWeb)", subscriber.Email, reference);

        var response = await PostAsync<CustomerResponse>("customers.json",
            new CreateCustomerRequest(customer, NewUniquenessToken()));
        _logger.LogInformation("Created Maxio customer {CustomerId}", response.Customer.Id);
        return new BillingCustomer(response.Customer.Id, reference);
    }

    public async Task<IReadOnlyList<PlanSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        var response = await GetAsync<List<SubscriptionResponse>>($"customers/{customerId}/subscriptions.json", cancellationToken);
        return response?.Select(s => ToPlanSubscription(s.Subscription)).ToList() ?? new List<PlanSubscription>();
    }

    public async Task<PlanSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await GetAsync<SubscriptionResponse>(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return response is null ? null : ToPlanSubscription(response.Subscription);
    }

    public async Task<PlanSubscription> CreateSubscriptionAsync(string reference, long customerId, string planHandle)
    {
        var subscription = new NewSubscription(planHandle, customerId, reference, PaymentCollectionMethod);

        var response = await PostAsync<SubscriptionResponse>("subscriptions.json",
            new CreateSubscriptionRequest(subscription, NewUniquenessToken()));
        _logger.LogInformation("Created Maxio subscription {SubscriptionId} to {PlanHandle} for customer {CustomerId}",
            response.Subscription.Id, planHandle, customerId);
        return ToPlanSubscription(response.Subscription);
    }

    // Must be random: Maxio refuses a token for 60 minutes after first use, even if that first request was rejected,
    // so one derived from the user and plan would lock the user out after a correctable error.
    private static string NewUniquenessToken() => Guid.NewGuid().ToString();

    private static decimal FromCents(long cents) => cents / 100m;

    private static PlanSubscription ToPlanSubscription(MaxioSubscription subscription) => new()
    {
        Id = subscription.Id,
        Reference = subscription.Reference,
        PlanHandle = subscription.Product?.Handle,
        PlanName = subscription.Product?.Name,
        Price = FromCents(subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0),
        Currency = subscription.Currency,
        Interval = subscription.Product?.Interval,
        IntervalUnit = subscription.Product?.IntervalUnit,
        State = subscription.State ?? "unknown",
        CreatedAt = subscription.CreatedAt,
        NextAssessmentAt = subscription.NextAssessmentAt,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false
    };

    /// <summary>Returns null on 404. Retries transient failures, which is safe for reads only.</summary>
    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var response = await SendAsync(HttpMethod.Get, path, null, _readTimeout, cancellationToken);
                if (response.StatusCode == HttpStatusCode.NotFound) return null;
                if ((int)response.StatusCode < 500 || attempt == MaxReadAttempts)
                {
                    await EnsureSuccessAsync(response, HttpMethod.Get, path);
                    return await ReadAsync<T>(response, path);
                }
            }
            catch (BillingUnavailableException ex) when (ex.InnerException is HttpRequestException && attempt < MaxReadAttempts)
            {
                // fall through to the next attempt
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt + Random.Shared.Next(100)), cancellationToken);
        }
    }

    private async Task<T> PostAsync<T>(string path, object body) where T : class
    {
        using var response = await SendAsync(HttpMethod.Post, path, body, _writeTimeout, CancellationToken.None);
        await EnsureSuccessAsync(response, HttpMethod.Post, path);
        return await ReadAsync<T>(response, path);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var settings = Settings;
        using var request = new HttpRequestMessage(method, new Uri(settings.GetBaseAddress(), path));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:X")));
        if (body is not null) request.Content = JsonContent.Create(body, body.GetType(), options: _jsonOptions);

        await _concurrency.WaitAsync(cancellationToken);
        try
        {
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout);
            return await _httpClient.SendAsync(request, timeoutSource.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogWarning(ex, "Maxio {Method} {Path} got no response", method, WithoutQuery(path));
            throw new BillingUnavailableException("Maxio did not respond.", ex);
        }
        finally
        {
            _concurrency.Release();
        }
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage response, HttpMethod method, string path)
    {
        if (response.IsSuccessStatusCode) return;

        var errors = ParseErrors(await response.Content.ReadAsStringAsync());
        _logger.LogWarning("Maxio {Method} {Path} failed with {StatusCode}: {Errors}",
            method, WithoutQuery(path), (int)response.StatusCode, string.Join(" ", errors));

        // 409 is Maxio's duplicate submission response. A read has nothing to reject: there, 422 means that Maxio has
        // blocked the whole account or site.
        if (method == HttpMethod.Post
            && response.StatusCode is (HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict))
        {
            throw new BillingRequestRejectedException(errors);
        }

        throw new BillingUnavailableException($"Maxio responded with status {(int)response.StatusCode}.");
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, string path) where T : class
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(_jsonOptions)
                ?? throw new BillingUnavailableException($"Maxio sent an empty response for {WithoutQuery(path)}.");
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new BillingUnavailableException($"Maxio sent an unreadable response for {WithoutQuery(path)}.", ex);
        }
    }

    // "errors" is a list of messages on most endpoints and an object of field -> message on some.
    private static IReadOnlyCollection<string> ParseErrors(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("errors", out var errors)) return Array.Empty<string>();

            return errors.ValueKind switch
            {
                JsonValueKind.Array => errors.EnumerateArray().Select(e => e.ToString()).ToList(),
                JsonValueKind.Object => errors.EnumerateObject().Select(e => $"{e.Name}: {e.Value}").ToList(),
                _ => new[] { errors.ToString() }
            };
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    // Lookup queries contain the user's name, which doesn't belong in logs.
    private static string WithoutQuery(string path) => path.Split('?')[0];
}

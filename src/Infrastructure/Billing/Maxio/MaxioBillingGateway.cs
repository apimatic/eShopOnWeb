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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// <see cref="ISubscriptionBillingGateway"/> over the Maxio Advanced Billing REST API.
/// </summary>
public class MaxioBillingGateway : ISubscriptionBillingGateway
{
    // The store captures no card, so subscriptions are invoiced. With "automatic" collection Maxio refuses
    // to create a paid subscription that has no payment method.
    private const string PaymentCollectionMethod = "remittance";

    private const int PageSize = 200;
    private const int MaxPages = 50;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _httpClient;
    private readonly IOptionsMonitor<MaxioOptions> _options;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient httpClient, IOptionsMonitor<MaxioOptions> options, IMemoryCache cache,
        ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _options = options;
        _cache = cache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var familyHandle = _options.CurrentValue.RequireProductFamilyHandle();
        var products = new List<MaxioProduct>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var path = $"product_families/handle:{Uri.EscapeDataString(familyHandle)}/products.json?page={page}&per_page={PageSize}";
            var batch = await SendAsync<List<ProductEnvelope>>(HttpMethod.Get, path, null, cancellationToken,
                notFoundIsNull: true)
                ?? throw new BillingException(BillingErrorKind.NotConfigured, "Subscription billing is not configured.",
                    innerException: new InvalidOperationException($"Product family '{familyHandle}' was not found."));

            products.AddRange(batch.Select(e => e.Product));
            if (batch.Count < PageSize) break;
        }

        var currency = await GetSiteCurrencyAsync(cancellationToken);

        // A product without a handle cannot be referred to, so it cannot be offered.
        return products
            .Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
            .Select(p => new SubscriptionPlan(p.Handle!, p.Name ?? p.Handle!, p.Description, p.PriceInCents, currency,
                p.Interval, p.IntervalUnit ?? "month", p.InitialChargeInCents ?? 0, p.TrialInterval,
                p.TrialInterval is null ? null : p.TrialIntervalUnit, p.RequireCreditCard))
            .ToList();
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        var envelope = await SendAsync<CustomerEnvelope>(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", null, cancellationToken,
            notFoundIsNull: true);

        return envelope is null ? null : new BillingCustomer(envelope.Customer.Id, envelope.Customer.Reference ?? reference);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer,
        CancellationToken cancellationToken = default)
    {
        var body = new CreateCustomerRequest(
            new CreateCustomer(customer.FirstName, customer.LastName, customer.Email, customer.Reference));
        var envelope = await SendAsync<CustomerEnvelope>(HttpMethod.Post, "customers.json", body, cancellationToken);

        _logger.LogInformation("Created Maxio customer {CustomerId}.", envelope!.Customer.Id);
        return new BillingCustomer(envelope.Customer.Id, envelope.Customer.Reference ?? customer.Reference);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        var envelopes = await SendAsync<List<SubscriptionEnvelope>>(HttpMethod.Get,
            $"customers/{customerId}/subscriptions.json", null, cancellationToken);

        return envelopes!.Select(e => Map(e.Subscription, customerId)).ToList();
    }

    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference,
        CancellationToken cancellationToken = default)
    {
        var envelope = await SendAsync<SubscriptionEnvelope>(HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", null, cancellationToken,
            notFoundIsNull: true);

        return envelope is null ? null : Map(envelope.Subscription, 0);
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(NewSubscription subscription,
        CancellationToken cancellationToken = default)
    {
        var body = new CreateSubscriptionRequest(new CreateSubscription(subscription.PlanHandle,
            subscription.CustomerId, subscription.Reference, PaymentCollectionMethod));
        var envelope = await SendAsync<SubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", body,
            cancellationToken);

        var created = Map(envelope!.Subscription, subscription.CustomerId);
        _logger.LogInformation("Created Maxio subscription {SubscriptionId} for customer {CustomerId} in state {State}.",
            created.Id, created.CustomerId, created.State);
        return created;
    }

    private static CustomerSubscription Map(MaxioSubscription s, long fallbackCustomerId) => new()
    {
        Id = s.Id,
        CustomerId = s.Customer?.Id ?? fallbackCustomerId,
        State = s.State ?? "unknown",
        Reference = s.Reference,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
        Currency = s.Currency,
        Interval = s.Product?.Interval,
        IntervalUnit = s.Product?.IntervalUnit,
        NextAssessmentAt = s.NextAssessmentAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        CreatedAt = s.CreatedAt,
        CancelAtEndOfPeriod = s.CancelAtEndOfPeriod ?? false,
        PaymentCollectionMethod = s.PaymentCollectionMethod,
        BalanceInCents = s.BalanceInCents ?? 0
    };

    private async Task<string> GetSiteCurrencyAsync(CancellationToken cancellationToken)
    {
        var cacheKey = $"maxio:currency:{_options.CurrentValue.ResolveBaseAddress()}";
        if (_cache.TryGetValue(cacheKey, out string? currency)) return currency!;

        var envelope = await SendAsync<SiteEnvelope>(HttpMethod.Get, "site.json", null, cancellationToken);
        return _cache.Set(cacheKey, envelope!.Site.Currency, TimeSpan.FromHours(1));
    }

    /// <returns>Null only when <paramref name="notFoundIsNull"/> is set and the resource does not exist.</returns>
    private async Task<T?> SendAsync<T>(HttpMethod method, string relativePath, object? body,
        CancellationToken cancellationToken, bool notFoundIsNull = false) where T : class
    {
        var options = _options.CurrentValue;
        using var request = new HttpRequestMessage(method, new Uri(options.ResolveBaseAddress(), relativePath));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.RequireApiKey()}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null) request.Content = JsonContent.Create(body, body.GetType(), options: JsonOptions);

        // Query strings carry user references, so only the path is logged.
        var route = relativePath.Split('?')[0];

        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);

            if (notFoundIsNull && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode) throw await ToExceptionAsync(method, route, response, cancellationToken);

            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
                ?? throw new JsonException("Empty response body.");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "Maxio {Method} {Route} could not be completed.", method, route);
            throw new BillingException(BillingErrorKind.Unavailable,
                "The billing service is currently unavailable.", innerException: ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Maxio {Method} {Route} timed out.", method, route);
            throw new BillingException(BillingErrorKind.Unavailable,
                "The billing service did not respond in time.", innerException: ex);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Maxio {Method} {Route} returned an unreadable response.", method, route);
            // For a write this leaves the outcome unknown, the same as a lost response.
            throw new BillingException(method == HttpMethod.Get ? BillingErrorKind.ProviderError : BillingErrorKind.Unavailable,
                "The billing service returned an unexpected response.", innerException: ex);
        }
    }

    private async Task<BillingException> ToExceptionAsync(HttpMethod method, string route, HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var status = (int)response.StatusCode;
        var errors = await ReadErrorsAsync(response, cancellationToken);
        _logger.LogWarning("Maxio {Method} {Route} failed with {Status}: {Errors}", method, route, status, errors);

        return response.StatusCode switch
        {
            HttpStatusCode.UnprocessableEntity => new BillingException(BillingErrorKind.Rejected,
                errors.Length > 0 ? $"The billing service rejected the request: {errors}" : "The billing service rejected the request."),
            HttpStatusCode.Conflict => new BillingException(BillingErrorKind.Conflict,
                "The billing service is already processing this request."),
            HttpStatusCode.TooManyRequests => new BillingException(BillingErrorKind.RateLimited,
                "The billing service is busy. Please try again shortly.",
                response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(60)),
            _ when status >= 500 => new BillingException(BillingErrorKind.Unavailable,
                "The billing service is currently unavailable."),
            _ => new BillingException(BillingErrorKind.ProviderError,
                "The billing service could not process the request.")
        };
    }

    /// <summary>Maxio reports errors as <c>{"errors": [...]}</c> or <c>{"errors": {"field": "message"}}</c>.</summary>
    private static async Task<string> ReadErrorsAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("errors", out var errors))
            {
                return string.Empty;
            }

            var messages = errors.ValueKind switch
            {
                JsonValueKind.Array => errors.EnumerateArray().Select(e => e.ToString()),
                JsonValueKind.Object => errors.EnumerateObject().Select(e => $"{e.Name}: {e.Value}"),
                _ => new[] { errors.ToString() }
            };
            return string.Join(" ", messages);
        }
        catch (JsonException)
        {
            return string.Empty;
        }
    }
}

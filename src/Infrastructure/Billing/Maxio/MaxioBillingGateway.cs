using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Talks to the Maxio Advanced Billing REST API.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PageSize = 200;

    // Invoices the shopper instead of charging a stored card. Maxio's default, "automatic", rejects a
    // paid plan when there is no payment method on file, and this flow does not capture one.
    private const string InvoiceCollection = "remittance";

    private const string CurrencyCacheKey = "maxio-site-currency";
    private static readonly TimeSpan CurrencyCacheDuration = TimeSpan.FromHours(1);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    private readonly MaxioOptions _options;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient http, IOptions<MaxioOptions> options, IMemoryCache cache, ILogger<MaxioBillingGateway> logger)
    {
        _http = http;
        _options = options.Value;
        _cache = cache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle);
        var products = await GetAllPagesAsync<ProductEnvelope>($"product_families/handle:{family}/products.json", cancellationToken);
        var currency = await GetSiteCurrencyAsync(cancellationToken);

        return products
            .Select(p => p.Product)
            .Where(p => !string.IsNullOrEmpty(p.Handle) && p.ArchivedAt is null)
            .Select(p => new SubscriptionPlan(
                p.Handle!,
                p.Name ?? p.Handle!,
                p.Description,
                FromCents(p.PriceInCents),
                currency,
                p.Interval ?? 1,
                p.IntervalUnit ?? "month",
                p.RequireCreditCard ?? false))
            .OrderBy(p => p.Price)
            .ThenBy(p => p.Name)
            .ToList();
    }

    public async Task<long?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        return (await ReadAsync<CustomerEnvelope>(response, cancellationToken)).Customer.Id;
    }

    public async Task<long?> TryCreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken)
    {
        var body = new CreateCustomerRequest(new CreateCustomerBody(customer.FirstName, customer.LastName, customer.Email, customer.Reference));

        using var response = await SendAsync(HttpMethod.Post, "customers.json", body, cancellationToken);
        if (await IsReferenceTakenAsync(response, cancellationToken))
        {
            return null;
        }

        return (await ReadAsync<CustomerEnvelope>(response, cancellationToken)).Customer.Id;
    }

    public async Task<IReadOnlyList<Subscription>> GetCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var subscriptions = await GetAllPagesAsync<SubscriptionEnvelope>($"customers/{customerId}/subscriptions.json", cancellationToken);

        return subscriptions.Select(s => ToSubscription(s.Subscription)).ToList();
    }

    public async Task<Subscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        return ToSubscription((await ReadAsync<SubscriptionEnvelope>(response, cancellationToken)).Subscription);
    }

    public async Task<Subscription?> TryCreateSubscriptionAsync(long customerId, string planHandle, string reference, CancellationToken cancellationToken)
    {
        var body = new CreateSubscriptionRequest(new CreateSubscriptionBody(customerId, planHandle, reference, InvoiceCollection));

        using var response = await SendAsync(HttpMethod.Post, "subscriptions.json", body, cancellationToken);
        if (await IsReferenceTakenAsync(response, cancellationToken))
        {
            return null;
        }

        return ToSubscription((await ReadAsync<SubscriptionEnvelope>(response, cancellationToken)).Subscription);
    }

    /// <summary>
    /// Products carry no currency of their own; they are priced in the site's. Plans are still worth
    /// showing without it, so a failure here is logged rather than propagated.
    /// </summary>
    private async Task<string?> GetSiteCurrencyAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(CurrencyCacheKey, out string? currency))
        {
            return currency;
        }

        try
        {
            using var response = await SendAsync(HttpMethod.Get, "site.json", null, cancellationToken);
            currency = (await ReadAsync<SiteEnvelope>(response, cancellationToken)).Site.Currency;
            return _cache.Set(CurrencyCacheKey, currency, CurrencyCacheDuration);
        }
        catch (Exception ex) when (ex is BillingUnavailableException or SubscriptionRejectedException)
        {
            _logger.LogWarning(ex, "Could not read the Maxio site currency; listing plans without it");
            return null;
        }
    }

    private async Task<List<T>> GetAllPagesAsync<T>(string path, CancellationToken cancellationToken)
    {
        var items = new List<T>();
        for (var page = 1; ; page++)
        {
            using var response = await SendAsync(HttpMethod.Get, $"{path}?page={page}&per_page={PageSize}", null, cancellationToken);
            var batch = await ReadAsync<List<T>>(response, cancellationToken);
            items.AddRange(batch);

            if (batch.Count < PageSize)
            {
                return items;
            }
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: Json);
        }

        try
        {
            return await _http.SendAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or ExecutionRejectedException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            // ExecutionRejectedException covers the resilience pipeline's timeouts, open circuit and full queue.
            throw new BillingUnavailableException("Maxio could not be reached", ex);
        }
    }

    private async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            var detail = await response.Content.ReadAsStringAsync(cancellationToken);
            _logger.LogError("Maxio answered {Method} {Path} with {StatusCode}: {Detail}",
                response.RequestMessage?.Method, response.RequestMessage?.RequestUri?.AbsolutePath, (int)response.StatusCode, detail);

            throw response.StatusCode == HttpStatusCode.UnprocessableEntity
                ? new SubscriptionRejectedException("The billing system declined the request")
                : new BillingUnavailableException($"Maxio answered with status {(int)response.StatusCode}");
        }

        try
        {
            return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken)
                ?? throw new BillingUnavailableException("Maxio returned an empty response");
        }
        catch (JsonException ex)
        {
            throw new BillingUnavailableException("Maxio returned an unreadable response", ex);
        }
    }

    /// <summary>
    /// Recognises Maxio's 422 <c>{"errors":["Reference: must be unique - that value has been taken."]}</c>.
    /// Maxio has no machine-readable code for it, so the message has to be matched.
    /// </summary>
    private static async Task<bool> IsReferenceTakenAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.StatusCode != HttpStatusCode.UnprocessableEntity)
        {
            return false;
        }

        var detail = await response.Content.ReadAsStringAsync(cancellationToken);
        return detail.Contains("reference", StringComparison.OrdinalIgnoreCase)
            && (detail.Contains("unique", StringComparison.OrdinalIgnoreCase) || detail.Contains("taken", StringComparison.OrdinalIgnoreCase));
    }

    private static Subscription ToSubscription(MaxioSubscription subscription) => new()
    {
        Id = subscription.Id,
        Reference = subscription.Reference,
        PlanHandle = subscription.Product?.Handle,
        PlanName = subscription.Product?.Name,
        // The price this subscription is on, which can differ from the plan's current price.
        Price = FromCents(subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents),
        Currency = subscription.Currency,
        Interval = subscription.Product?.Interval,
        IntervalUnit = subscription.Product?.IntervalUnit,
        State = subscription.State ?? "unknown",
        StartedAt = (subscription.ActivatedAt ?? subscription.CreatedAt)?.ToUniversalTime(),
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt?.ToUniversalTime(),
        NextAssessmentAt = subscription.NextAssessmentAt?.ToUniversalTime(),
        CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false
    };

    private static decimal FromCents(long? cents) => (cents ?? 0) / 100m;
}

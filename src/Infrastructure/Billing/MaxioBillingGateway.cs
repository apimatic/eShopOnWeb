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

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Talks to the Maxio Advanced Billing REST API.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PageSize = 200; // the maximum Maxio allows
    private const string LastNamePlaceholder = "eShopOnWeb";
    private const string CurrencyCacheKey = "maxio-site-currency";

    // Bill by invoice. The default, "automatic", charges a stored payment method,
    // and Maxio rejects such a signup when the customer has none on file.
    private const string InvoiceCollectionMethod = "remittance";

    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _httpClient;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;
    private readonly string _productFamilyHandle;

    public MaxioBillingGateway(HttpClient httpClient, IOptions<MaxioOptions> options, IMemoryCache cache,
        ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _cache = cache;
        _logger = logger;
        _productFamilyHandle = options.Value.ProductFamilyHandle!;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var products = await GetAllPagesAsync<ProductEnvelope>(
            $"product_families/handle:{Uri.EscapeDataString(_productFamilyHandle)}/products.json", cancellationToken);
        var currency = await GetSiteCurrencyAsync(cancellationToken);

        return products
            .Select(p => p.Product)
            .OfType<MaxioProduct>()
            // Products without a handle cannot be addressed reliably, as numeric ids are not stable.
            .Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
            .Select(p => new SubscriptionPlan(
                p.Handle!,
                p.Name ?? p.Handle!,
                p.Description,
                ToAmount(p.PriceInCents) ?? 0,
                currency,
                p.Interval ?? 1,
                p.IntervalUnit ?? "month",
                p.RequireCreditCard ?? false,
                ToAmount(p.InitialChargeInCents),
                ToAmount(p.TrialPriceInCents),
                p.TrialInterval,
                p.TrialIntervalUnit))
            .OrderBy(p => p.Price)
            .ToList();
    }

    public async Task<long?> FindCustomerIdAsync(string customerReference, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(customerReference)}", null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        var envelope = await ReadAsync<CustomerEnvelope>(response, cancellationToken);
        return envelope.Customer?.Id ?? throw UnexpectedBody(response);
    }

    public async Task<long> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        // Maxio requires both names, but eShopOnWeb does not collect any.
        var firstName = subscriber.Email.Split('@')[0];
        var body = new CreateCustomerEnvelope(new CreateMaxioCustomer(
            string.IsNullOrWhiteSpace(firstName) ? subscriber.UserName : firstName,
            LastNamePlaceholder,
            subscriber.Email,
            subscriber.BillingReference));

        using var response = await SendAsync(HttpMethod.Post, "customers.json", JsonContent.Create(body, options: _jsonOptions), cancellationToken);
        var envelope = await ReadAsync<CustomerEnvelope>(response, cancellationToken);
        return envelope.Customer?.Id ?? throw UnexpectedBody(response);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        // Paging is not documented for this endpoint, but it does cap the list at 20 unless asked for more.
        var subscriptions = await GetAllPagesAsync<SubscriptionEnvelope>($"customers/{customerId}/subscriptions.json", cancellationToken);
        return subscriptions.Select(s => s.Subscription).OfType<MaxioSubscription>().Select(ToSubscription).ToList();
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string subscriptionReference,
        CancellationToken cancellationToken = default)
    {
        var body = new CreateSubscriptionEnvelope(new CreateMaxioSubscription(
            planHandle, customerId, InvoiceCollectionMethod, subscriptionReference));

        using var response = await SendAsync(HttpMethod.Post, "subscriptions.json", JsonContent.Create(body, options: _jsonOptions), cancellationToken);
        var envelope = await ReadAsync<SubscriptionEnvelope>(response, cancellationToken);
        return ToSubscription(envelope.Subscription ?? throw UnexpectedBody(response));
    }

    /// <summary>
    /// Products are priced in the site's currency but don't state it. Plans are still useful without it, so failing to
    /// read it is not fatal.
    /// </summary>
    private async Task<string?> GetSiteCurrencyAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(CurrencyCacheKey, out string? cached))
        {
            return cached;
        }

        try
        {
            using var response = await SendAsync(HttpMethod.Get, "site.json", null, cancellationToken);
            var currency = (await ReadAsync<SiteEnvelope>(response, cancellationToken)).Site?.Currency;
            return _cache.Set(CurrencyCacheKey, currency, TimeSpan.FromHours(1));
        }
        catch (BillingException ex)
        {
            _logger.LogWarning(ex, "Could not read the currency of the Maxio site; plans are listed without it");
            return null;
        }
    }

    private async Task<List<T>> GetAllPagesAsync<T>(string path, CancellationToken cancellationToken)
    {
        var items = new List<T>();
        for (var page = 1; ; page++)
        {
            using var response = await SendAsync(HttpMethod.Get, $"{path}?page={page}&per_page={PageSize}", null, cancellationToken);
            var pageItems = await ReadAsync<List<T>>(response, cancellationToken);
            items.AddRange(pageItems);
            if (pageItems.Count < PageSize)
            {
                return items;
            }
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        try
        {
            return await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogError(ex, "Maxio request {Method} {Path} failed", method, path);
            throw new BillingUnavailableException(ex);
        }
    }

    private async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken) where T : class
    {
        if (!response.IsSuccessStatusCode)
        {
            throw await ToExceptionAsync(response, cancellationToken);
        }

        try
        {
            return await response.Content.ReadFromJsonAsync<T>(_jsonOptions, cancellationToken) ?? throw UnexpectedBody(response);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw UnexpectedBody(response, ex);
        }
    }

    private async Task<BillingException> ToExceptionAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var errors = ParseErrors(await response.Content.ReadAsStringAsync(cancellationToken));
        var isWrite = response.RequestMessage?.Method != HttpMethod.Get;
        _logger.Log(response.StatusCode == HttpStatusCode.UnprocessableEntity && isWrite ? LogLevel.Warning : LogLevel.Error,
            "Maxio responded {StatusCode} to {Method} {Uri}: {Errors}",
            (int)response.StatusCode, response.RequestMessage?.Method, response.RequestMessage?.RequestUri, string.Join(" ", errors));

        return response.StatusCode switch
        {
            // Maxio also answers 422 to reads, when it blocks the whole site; that is nothing the shopper can act on.
            HttpStatusCode.UnprocessableEntity when isWrite => new BillingRejectedException(errors),
            // 409 means the same submission was already received, with an unknown outcome.
            HttpStatusCode.Conflict or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests => new BillingUnavailableException(),
            >= HttpStatusCode.InternalServerError => new BillingUnavailableException(),
            // Wrong credentials, site or product family.
            _ => new BillingConfigurationException()
        };
    }

    private BillingUnavailableException UnexpectedBody(HttpResponseMessage response, Exception? innerException = null)
    {
        _logger.LogError(innerException, "Maxio responded {StatusCode} to {Method} {Uri} with an unexpected body",
            (int)response.StatusCode, response.RequestMessage?.Method, response.RequestMessage?.RequestUri);
        return new BillingUnavailableException(innerException);
    }

    /// <summary>
    /// "errors" is a list of messages on most endpoints, and an object of messages by field on some.
    /// </summary>
    private static IReadOnlyCollection<string> ParseErrors(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("errors", out var errors))
            {
                return Array.Empty<string>();
            }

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

    private static CustomerSubscription ToSubscription(MaxioSubscription subscription) => new(
        subscription.Id,
        subscription.Product?.Handle,
        subscription.Product?.Name,
        // The price the shopper signed up for, which may differ from the plan's current price.
        ToAmount(subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents) ?? 0,
        subscription.Currency,
        subscription.Product?.Interval,
        subscription.Product?.IntervalUnit,
        subscription.State ?? "unknown",
        subscription.NextAssessmentAt?.ToUniversalTime(),
        subscription.CurrentPeriodEndsAt?.ToUniversalTime(),
        subscription.CancelAtEndOfPeriod ?? false,
        subscription.CreatedAt?.ToUniversalTime(),
        subscription.CanceledAt?.ToUniversalTime());

    private static decimal? ToAmount(long? cents) => cents / 100m;
}

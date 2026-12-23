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
using Polly;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// <see cref="IBillingGateway"/> for Maxio Advanced Billing, written against Maxio's OpenAPI specification.
/// </summary>
/// <remarks>
/// The HTTP pipeline (see <see cref="MaxioServiceCollectionExtensions"/>) retries every request, including POSTs.
/// That is safe only because each create carries a unique reference: repeating one that did succeed is refused with
/// a 422 instead of creating a duplicate. Any new write added here has to preserve that property.
/// </remarks>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PageSize = 200; // The maximum Maxio allows

    // Invoice the shopper rather than charging a stored card. With "automatic", Maxio refuses to create a paid
    // subscription without a payment profile, even when the product does not require one.
    private const string PaymentCollectionMethod = "remittance";

    private static readonly TimeSpan _currencyCacheDuration = TimeSpan.FromHours(1);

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

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var family = GetSettings().ProductFamilyHandle;
        var path = $"product_families/{Uri.EscapeDataString($"handle:{family}")}/products.json";

        var currencyTask = GetSiteCurrencyAsync(cancellationToken);
        var products = await GetAllPagesAsync<ProductResponse>(path, query: null, cancellationToken);
        var currency = await currencyTask;

        return products
            .Select(r => r.Product)
            // A product without a handle has no stable identifier to subscribe by
            .Where(p => p is { ArchivedAt: null } && !string.IsNullOrEmpty(p.Handle))
            .Select(p => new SubscriptionPlan
            {
                Handle = p!.Handle!,
                Name = p.Name ?? p.Handle!,
                Description = string.IsNullOrWhiteSpace(p.Description) ? null : p.Description,
                Price = FromCents(p.PriceInCents),
                Currency = currency,
                Interval = p.Interval ?? 1,
                IntervalUnit = p.IntervalUnit,
                SetupFee = FromCents(p.InitialChargeInCents),
                TrialPrice = FromCents(p.TrialPriceInCents),
                TrialInterval = p.TrialInterval,
                TrialIntervalUnit = p.TrialInterval is null ? null : p.TrialIntervalUnit,
                RequiresPaymentMethod = p.RequireCreditCard
            })
            .OrderBy(p => p.Price)
            .ThenBy(p => p.Name, StringComparer.Ordinal)
            .ToList();
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync<CustomerResponse>(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", body: null, cancellationToken, notFoundAsNull: true);
        return response is null ? null : ToBillingCustomer(response);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default)
    {
        var body = new CreateCustomerRequest(
            new CreateCustomer(customer.FirstName, customer.LastName, customer.Email, customer.Reference));
        var response = await SendAsync<CustomerResponse>(HttpMethod.Post, "customers.json", body, cancellationToken);
        return ToBillingCustomer(response!);
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        // Not customers/{id}/subscriptions.json: that returns only the first 20 and documents no paging parameters.
        var responses = await GetAllPagesAsync<SubscriptionResponse>("subscriptions.json", $"customer_id={customerId}", cancellationToken);
        return responses.Select(ToSubscription).ToList();
    }

    public async Task<Subscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync<SubscriptionResponse>(HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", body: null, cancellationToken, notFoundAsNull: true);
        return response is null ? null : ToSubscription(response);
    }

    public async Task<Subscription> CreateSubscriptionAsync(NewSubscription subscription, CancellationToken cancellationToken = default)
    {
        var body = new CreateSubscriptionRequest(new CreateSubscription(
            subscription.PlanHandle, subscription.CustomerId, subscription.Reference, PaymentCollectionMethod));
        var response = await SendAsync<SubscriptionResponse>(HttpMethod.Post, "subscriptions.json", body, cancellationToken);
        return ToSubscription(response!);
    }

    /// <summary>
    /// Products carry no currency; their prices are in the site's. It is informational, so a failure to read it
    /// must not take the plans down with it.
    /// </summary>
    private async Task<string?> GetSiteCurrencyAsync(CancellationToken cancellationToken)
    {
        var cacheKey = $"maxio-site-currency:{GetSettings().GetBaseAddress()}";
        if (_cache.TryGetValue(cacheKey, out string? currency))
        {
            return currency;
        }

        try
        {
            var response = await SendAsync<SiteResponse>(HttpMethod.Get, "site.json", body: null, cancellationToken);
            currency = response!.Site?.Currency;
        }
        catch (Exception ex) when (ex is BillingUnavailableException or BillingRequestRejectedException)
        {
            _logger.LogWarning(ex, "Could not read the Maxio site's currency; plans are listed without one");
            return null;
        }

        if (currency is not null)
        {
            _cache.Set(cacheKey, currency, _currencyCacheDuration);
        }

        return currency;
    }

    private async Task<List<T>> GetAllPagesAsync<T>(string path, string? query, CancellationToken cancellationToken)
    {
        var items = new List<T>();
        for (var page = 1; ; page++)
        {
            var prefix = query is null ? string.Empty : query + "&";
            var pageItems = await SendAsync<List<T>>(HttpMethod.Get,
                $"{path}?{prefix}page={page}&per_page={PageSize}", body: null, cancellationToken);
            items.AddRange(pageItems!);
            if (pageItems!.Count < PageSize)
            {
                return items;
            }
        }
    }

    /// <returns>The response body, or null only when <paramref name="notFoundAsNull"/> is set and Maxio returned a 404.</returns>
    private async Task<T?> SendAsync<T>(HttpMethod method, string relativeUrl, object? body,
        CancellationToken cancellationToken, bool notFoundAsNull = false) where T : class
    {
        var settings = GetSettings();
        // Leave the query string out of the logs
        var operation = $"{method} {relativeUrl.Split('?')[0]}";

        using var request = new HttpRequestMessage(method, new Uri(settings.GetBaseAddress(), relativeUrl));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        // The specification's BasicAuth scheme: the API key is the user name and the password is "x"
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:x")));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: _jsonOptions);
        }

        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<T>(_jsonOptions, cancellationToken)
                    ?? throw new JsonException("The response body was empty.");
            }

            if (response.StatusCode == HttpStatusCode.NotFound && notFoundAsNull)
            {
                return null;
            }

            if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                var errors = ParseErrors(await response.Content.ReadAsStringAsync(cancellationToken));
                _logger.LogWarning("Maxio rejected {Operation}: {Errors}", operation, errors);
                throw new BillingRequestRejectedException(errors);
            }

            _logger.LogError("Maxio request {Operation} failed with status {StatusCode}", operation, (int)response.StatusCode);
            throw new BillingUnavailableException();
        }
        catch (Exception ex) when (ex is HttpRequestException or ExecutionRejectedException or JsonException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogError(ex, "Maxio request {Operation} failed", operation);
            throw new BillingUnavailableException(ex);
        }
    }

    // Validated on use rather than at startup, so that the rest of the API keeps working without Maxio configured.
    private MaxioSettings GetSettings()
    {
        try
        {
            return _options.Value;
        }
        catch (OptionsValidationException ex)
        {
            _logger.LogError("Maxio is not configured correctly: {Failures}", ex.Failures);
            throw new BillingUnavailableException(ex);
        }
    }

    /// <summary>
    /// Reads the specification's 422 bodies: {"errors": ["..."]}, or {"errors": {"customer": "..."}}.
    /// </summary>
    private static string[] ParseErrors(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("errors", out var errors))
            {
                return Array.Empty<string>();
            }

            return errors.ValueKind switch
            {
                JsonValueKind.Array => errors.EnumerateArray().Select(e => e.ToString()).ToArray(),
                JsonValueKind.Object => errors.EnumerateObject().Select(e => $"{e.Name}: {e.Value}").ToArray(),
                _ => new[] { errors.ToString() }
            };
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private static BillingCustomer ToBillingCustomer(CustomerResponse response)
    {
        var customer = response.Customer ?? throw IncompleteResponse("customer");
        return new BillingCustomer(customer.Id);
    }

    private static Subscription ToSubscription(SubscriptionResponse response)
    {
        var subscription = response.Subscription ?? throw IncompleteResponse("subscription");
        return new Subscription
        {
            Id = subscription.Id,
            Reference = subscription.Reference,
            State = subscription.State ?? throw IncompleteResponse("subscription state"),
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name,
            Price = FromCents(subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0),
            Currency = subscription.Currency,
            Interval = subscription.Product?.Interval,
            IntervalUnit = subscription.Product?.IntervalUnit,
            CreatedAt = subscription.CreatedAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            NextAssessmentAt = subscription.NextAssessmentAt,
            CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false
        };
    }

    private static BillingUnavailableException IncompleteResponse(string missing) =>
        new(new JsonException($"The Maxio response did not contain a {missing}."));

    private static decimal FromCents(long cents) => cents / 100m;

    private static decimal? FromCents(long? cents) => cents is null ? null : FromCents(cents.Value);
}

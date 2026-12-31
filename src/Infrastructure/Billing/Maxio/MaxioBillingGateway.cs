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
using Polly.Timeout;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Talks to the Maxio Advanced Billing REST API. Base address, credentials and retries are configured on the
/// injected client by <see cref="MaxioServiceCollectionExtensions.AddMaxioBilling"/>.
/// </summary>
public class MaxioBillingGateway : ISubscriptionBillingGateway
{
    private const int PageSize = 200; // the maximum Maxio allows
    private const string CurrencyCacheKey = "maxio-site-currency";

    // The shop does not capture cards. Maxio's default, "automatic", refuses the signup unless a payment method is
    // on file; "remittance" invoices the customer instead.
    private const string CollectionMethod = "remittance";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;
    private readonly string _familyHandle;

    public MaxioBillingGateway(HttpClient http,
        IOptions<MaxioSettings> settings,
        IMemoryCache cache,
        ILogger<MaxioBillingGateway> logger)
    {
        _http = http;
        _cache = cache;
        _logger = logger;
        _familyHandle = settings.Value.ProductFamilyHandle!;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var products = await GetAllPagesAsync<ProductResponse>(
            $"product_families/handle:{Uri.EscapeDataString(_familyHandle)}/products.json", cancellationToken);
        var currency = await GetSiteCurrencyAsync(cancellationToken);

        return products
            .Select(r => r.Product)
            .OfType<MaxioProduct>()
            // A product without a handle cannot be referred to in a way that survives a catalog re-seed.
            .Where(p => p.ArchivedAt == null && !string.IsNullOrEmpty(p.Handle))
            .Select(p => new SubscriptionPlan(
                p.Handle!,
                p.Name ?? p.Handle!,
                p.Description,
                Required(p.PriceInCents, "product.price_in_cents"),
                currency,
                Required(p.Interval, "product.interval"),
                p.IntervalUnit ?? throw MissingField("product.interval_unit"),
                p.InitialChargeInCents ?? 0,
                p.RequireCreditCard ?? false))
            .OrderBy(p => p.PriceInCents)
            .ToList();
    }

    public async Task<long?> FindCustomerAsync(string customerReference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<CustomerResponse>(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(customerReference)}", null, notFoundIsNull: true, cancellationToken);
        return response == null ? null : (response.Customer ?? throw MissingField("customer")).Id;
    }

    public async Task<long> CreateCustomerAsync(string customerReference, string email, CancellationToken cancellationToken)
    {
        // Maxio insists on both names, but the shop only knows its users by email.
        var body = new CreateCustomerRequest(new CreateCustomer(email.Split('@')[0], "(eShopOnWeb)", email, customerReference));
        var response = await SendAsync<CustomerResponse>(HttpMethod.Post, "customers.json", body, notFoundIsNull: false, cancellationToken);
        return (response!.Customer ?? throw MissingField("customer")).Id;
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var responses = await GetAllPagesAsync<SubscriptionResponse>($"customers/{customerId}/subscriptions.json", cancellationToken);
        return responses.Select(ToSubscription).ToList();
    }

    public async Task<Subscription?> FindSubscriptionAsync(string subscriptionReference, CancellationToken cancellationToken)
    {
        var response = await SendAsync<SubscriptionResponse>(HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(subscriptionReference)}", null, notFoundIsNull: true, cancellationToken);
        return response == null ? null : ToSubscription(response);
    }

    public async Task<Subscription> CreateSubscriptionAsync(long customerId, string planHandle, string subscriptionReference, CancellationToken cancellationToken)
    {
        var body = new CreateSubscriptionRequest(new CreateSubscription(customerId, planHandle, subscriptionReference, CollectionMethod));
        var response = await SendAsync<SubscriptionResponse>(HttpMethod.Post, "subscriptions.json", body, notFoundIsNull: false, cancellationToken);
        return ToSubscription(response!);
    }

    /// <summary>
    /// Products carry no currency; it is a property of the site. Prices remain useful without it, so failing to
    /// read it does not fail the caller.
    /// </summary>
    private async Task<string?> GetSiteCurrencyAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(CurrencyCacheKey, out string? currency))
        {
            return currency;
        }

        try
        {
            var response = await SendAsync<SiteResponse>(HttpMethod.Get, "site.json", null, notFoundIsNull: true, cancellationToken);
            currency = response?.Site?.Currency;
        }
        catch (Exception ex) when (ex is BillingUnavailableException or BillingRejectedException)
        {
            _logger.LogWarning(ex, "Could not read the Maxio site currency");
        }

        return _cache.Set(CurrencyCacheKey, currency, currency == null ? TimeSpan.FromMinutes(1) : TimeSpan.FromHours(1));
    }

    private async Task<List<T>> GetAllPagesAsync<T>(string path, CancellationToken cancellationToken)
    {
        var items = new List<T>();
        for (var page = 1; ; page++)
        {
            var batch = await SendAsync<List<T>>(HttpMethod.Get, $"{path}?page={page}&per_page={PageSize}", null, notFoundIsNull: false, cancellationToken);
            items.AddRange(batch!);
            if (batch!.Count < PageSize)
            {
                return items;
            }
        }
    }

    /// <returns>The response body; null only for a 404 when <paramref name="notFoundIsNull"/> is set.</returns>
    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body, bool notFoundIsNull, CancellationToken cancellationToken)
        where T : class
    {
        // Logged and reported without the query string, which carries customer references.
        var operation = $"{method} {path.Split('?')[0]}";
        try
        {
            using var request = new HttpRequestMessage(method, path);
            if (body != null)
            {
                request.Content = JsonContent.Create(body, body.GetType(), options: JsonOptions);
            }

            using var response = await _http.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
                    ?? throw new BillingUnavailableException($"Maxio returned an empty body for {operation}");
            }
            if (response.StatusCode == HttpStatusCode.NotFound && notFoundIsNull)
            {
                return null;
            }

            var errors = ParseErrors(await response.Content.ReadAsStringAsync(cancellationToken));
            _logger.LogWarning("Maxio answered {Operation} with {StatusCode}: {Errors}",
                operation, (int)response.StatusCode, string.Join("; ", errors));

            if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                throw new BillingRejectedException(errors, errors.Any(IsReferenceTaken));
            }

            throw new BillingUnavailableException(response.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => $"Maxio refused the configured credentials for {operation}",
                HttpStatusCode.NotFound => $"Maxio does not know the resource of {operation}; check the configured site and product family",
                _ => $"Maxio answered {operation} with status {(int)response.StatusCode}"
            });
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutRejectedException or JsonException or NotSupportedException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new BillingUnavailableException($"No usable answer from Maxio for {operation}", ex);
        }
    }

    // Maxio has no error codes; the message reads "Reference: must be unique - that value has been taken."
    private static bool IsReferenceTaken(string error)
        => error.StartsWith("reference", StringComparison.OrdinalIgnoreCase)
            && (error.Contains("taken", StringComparison.OrdinalIgnoreCase) || error.Contains("unique", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// "errors" is a list of messages on most endpoints and an object keyed by field on others. Failures from in
    /// front of the API are not JSON at all.
    /// </summary>
    private static IReadOnlyList<string> ParseErrors(string body)
    {
        var messages = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("errors", out var errors))
            {
                Collect(errors, null);
            }
        }
        catch (JsonException)
        {
        }
        return messages.Count > 0 ? messages : new[] { "no details given" };

        void Collect(JsonElement element, string? field)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    messages.Add(field == null ? element.GetString()! : $"{field}: {element.GetString()}");
                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray())
                    {
                        Collect(item, field);
                    }
                    break;
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject())
                    {
                        Collect(property.Value, property.Name);
                    }
                    break;
            }
        }
    }

    private static Subscription ToSubscription(SubscriptionResponse response)
    {
        var subscription = response.Subscription ?? throw MissingField("subscription");
        var state = subscription.State ?? throw MissingField("subscription.state");
        var cancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false;

        // Maxio keeps reporting an assessment date for subscriptions that will not be charged again.
        var willRenew = !cancelAtEndOfPeriod && !Subscription.IsEndedState(state);

        return new Subscription(
            subscription.Id,
            subscription.Reference,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            Required(subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents, "subscription.product_price_in_cents"),
            subscription.Currency,
            subscription.Product?.Interval,
            subscription.Product?.IntervalUnit,
            state,
            cancelAtEndOfPeriod,
            subscription.CurrentPeriodEndsAt,
            willRenew ? subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt : null,
            subscription.CreatedAt);
    }

    private static T Required<T>(T? value, string field) where T : struct => value ?? throw MissingField(field);

    private static BillingUnavailableException MissingField(string field) => new($"Maxio's response lacks '{field}'");
}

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

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Talks to the Maxio Advanced Billing REST API.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PAGE_SIZE = 200; // the maximum Maxio allows
    private const string CURRENCY_CACHE_KEY = "maxio-site-currency";

    // Plans are subscribed to without capturing a card, so Maxio has to invoice the shopper. With "automatic"
    // collection it rejects the signup because there is no payment method to charge the first period to.
    private const string COLLECTION_METHOD = "remittance";

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient httpClient, IOptions<MaxioOptions> options, IMemoryCache cache, ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _cache = cache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var products = await GetAllPagesAsync<ProductResponse>(
            $"product_families/handle:{Uri.EscapeDataString(_options.ProductFamilyHandle!)}/products.json", cancellationToken);
        var currency = await GetSiteCurrencyAsync(cancellationToken);

        return products
            .Select(p => p.Product)
            // Products without a handle cannot be referred to in a stable way.
            .Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
            .Select(p => new SubscriptionPlan
            {
                Handle = p.Handle!,
                Name = p.Name ?? p.Handle!,
                Description = p.Description,
                Price = FromCents(p.PriceInCents) ?? 0,
                Currency = currency,
                Interval = p.Interval ?? 1,
                IntervalUnit = p.IntervalUnit,
                SetupFee = FromCents(p.InitialChargeInCents),
                TrialPrice = FromCents(p.TrialPriceInCents),
                TrialInterval = p.TrialInterval,
                TrialIntervalUnit = p.TrialInterval is null ? null : p.TrialIntervalUnit,
                RequiresPaymentMethod = p.RequireCreditCard ?? false
            })
            .OrderBy(p => p.Price)
            .ToList();
    }

    public async Task<long?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Get, $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", null, cancellationToken);
        return response.StatusCode == HttpStatusCode.NotFound
            ? null
            : (await ReadAsync<CustomerResponse>(response, cancellationToken)).Customer.Id;
    }

    public async Task<long> CreateCustomerAsync(string reference, Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        // Maxio insists on a first and last name, neither of which eShopOnWeb knows.
        var name = subscriber.Email.Split('@')[0];
        var request = new CreateCustomerRequest(new CreateCustomer(name, name, subscriber.Email, reference));

        using var response = await SendAsync(HttpMethod.Post, "customers.json", request, cancellationToken);
        return (await ReadAsync<CustomerResponse>(response, cancellationToken)).Customer.Id;
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var subscriptions = await GetAllPagesAsync<SubscriptionResponse>($"customers/{customerId}/subscriptions.json", cancellationToken);
        return subscriptions.Select(s => ToCustomerSubscription(s.Subscription)).ToList();
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(string reference, long customerId, string planHandle, CancellationToken cancellationToken = default)
    {
        var request = new CreateSubscriptionRequest(new CreateSubscription(planHandle, customerId, reference, COLLECTION_METHOD));

        using var response = await SendAsync(HttpMethod.Post, "subscriptions.json", request, cancellationToken);
        return ToCustomerSubscription((await ReadAsync<SubscriptionResponse>(response, cancellationToken)).Subscription);
    }

    private static CustomerSubscription ToCustomerSubscription(MaxioSubscription subscription) => new()
    {
        Id = subscription.Id,
        Reference = subscription.Reference,
        PlanHandle = subscription.Product?.Handle,
        PlanName = subscription.Product?.Name,
        // What this subscriber pays, which can differ from the current price of the plan.
        Price = FromCents(subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents) ?? 0,
        Currency = subscription.Currency,
        Interval = subscription.Product?.Interval,
        IntervalUnit = subscription.Product?.IntervalUnit,
        State = subscription.State ?? "unknown",
        CreatedAt = subscription.CreatedAt?.ToUniversalTime(),
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt?.ToUniversalTime(),
        NextAssessmentAt = subscription.NextAssessmentAt?.ToUniversalTime(),
        CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false
    };

    private static decimal? FromCents(long? cents) => cents / 100m;

    // Products do not carry a currency; they are priced in the currency of the site.
    private async Task<string?> GetSiteCurrencyAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(CURRENCY_CACHE_KEY, out string? currency))
        {
            return currency;
        }

        try
        {
            using var response = await SendAsync(HttpMethod.Get, "site.json", null, cancellationToken);
            currency = (await ReadAsync<SiteResponse>(response, cancellationToken)).Site.Currency;
            return _cache.Set(CURRENCY_CACHE_KEY, currency, TimeSpan.FromHours(1));
        }
        catch (BillingException ex)
        {
            _logger.LogWarning(ex, "Could not determine the currency of the Maxio site; plans are listed without it.");
            return null;
        }
    }

    private async Task<List<T>> GetAllPagesAsync<T>(string path, CancellationToken cancellationToken)
    {
        var items = new List<T>();
        for (var page = 1; ; page++)
        {
            using var response = await SendAsync(HttpMethod.Get, $"{path}?page={page}&per_page={PAGE_SIZE}", null, cancellationToken);
            var batch = await ReadAsync<List<T>>(response, cancellationToken);
            items.AddRange(batch);
            if (batch.Count < PAGE_SIZE)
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
            request.Content = JsonContent.Create(body, body.GetType(), options: MaxioJson.Options);
        }

        try
        {
            return await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (Exception ex) when (IsConnectionFailure(ex, cancellationToken))
        {
            throw Unavailable(ex);
        }
    }

    private async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken) where T : class
    {
        try
        {
            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<T>(MaxioJson.Options, cancellationToken)
                    ?? throw new JsonException("The response is empty.");
            }

            throw await ToExceptionAsync(response, cancellationToken);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Maxio sent an unexpected response to {Method} {Path}.",
                response.RequestMessage?.Method, response.RequestMessage?.RequestUri?.AbsolutePath);
            throw Misconfigured(ex);
        }
        catch (Exception ex) when (IsConnectionFailure(ex, cancellationToken))
        {
            throw Unavailable(ex);
        }
    }

    private async Task<BillingException> ToExceptionAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var errors = ParseErrors(await response.Content.ReadAsStringAsync(cancellationToken));
        var statusCode = (int)response.StatusCode;

        if (response.StatusCode == HttpStatusCode.UnprocessableEntity
            // e.g. "Reference: must be unique - that value has been taken."
            && errors.Any(e => e.StartsWith("Reference", StringComparison.OrdinalIgnoreCase) && e.Contains("taken", StringComparison.OrdinalIgnoreCase)))
        {
            return new BillingException(BillingError.ReferenceTaken, "The reference is already in use.");
        }

        // The query string is left out because it can contain the shopper's user name.
        _logger.LogError("Maxio answered {Method} {Path} with {StatusCode}: {Errors}",
            response.RequestMessage?.Method, response.RequestMessage?.RequestUri?.AbsolutePath, statusCode, string.Join(" ", errors));

        return response.StatusCode switch
        {
            HttpStatusCode.UnprocessableEntity => new BillingException(BillingError.Rejected,
                $"The billing system did not accept the request. {string.Join(" ", errors)}".TrimEnd()),
            HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout => Unavailable(),
            _ when statusCode >= 500 => Unavailable(),
            _ => Misconfigured()
        };
    }

    // Errors come as {"errors": ["..."]} or, from some endpoints, as {"errors": {"field": ["..."]}}.
    private static List<string> ParseErrors(string body)
    {
        var errors = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("errors", out var element))
            {
                Collect(element, null);
            }
        }
        catch (JsonException)
        {
            // Not every error has a JSON body; e.g. refused credentials are reported as plain text.
        }

        return errors;

        void Collect(JsonElement element, string? field)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray()) Collect(item, field);
                    break;
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject()) Collect(property.Value, property.Name);
                    break;
                case JsonValueKind.String:
                    errors.Add(field is null ? element.GetString()! : $"{field}: {element.GetString()}");
                    break;
            }
        }
    }

    private static bool IsConnectionFailure(Exception exception, CancellationToken cancellationToken)
        => exception is HttpRequestException or System.IO.IOException
            // A timeout, as opposed to our caller having given up.
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    private static BillingException Unavailable(Exception? innerException = null)
        => new(BillingError.Unavailable, "The billing system is currently unavailable. Please try again later.", innerException);

    private static BillingException Misconfigured(Exception? innerException = null)
        => new(BillingError.Misconfigured, "The billing system could not process the request.", innerException);
}

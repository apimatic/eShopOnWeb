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
/// Talks to the Maxio Advanced Billing REST API.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int MaxAttempts = 3;
    private const int PageSize = 200; // the most Maxio returns per page
    private static readonly TimeSpan _currencyCacheDuration = TimeSpan.FromHours(1);

    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;
    private readonly TimeProvider _timeProvider;

    public MaxioBillingGateway(HttpClient httpClient,
        IOptionsSnapshot<MaxioOptions> options,
        IMemoryCache cache,
        ILogger<MaxioBillingGateway> logger,
        TimeProvider timeProvider)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _cache = cache;
        _logger = logger;
        _timeProvider = timeProvider;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle ?? string.Empty);
        var products = await ListAllAsync<ProductEnvelope>($"product_families/handle:{family}/products.json", cancellationToken);
        var currency = await GetSiteCurrencyAsync(cancellationToken);

        return products
            .Select(p => p.Product)
            .Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
            .Select(p => new SubscriptionPlan(
                p.Handle!,
                p.Name ?? p.Handle!,
                string.IsNullOrWhiteSpace(p.Description) ? null : p.Description,
                FromCents(p.PriceInCents),
                currency,
                p.Interval ?? 1,
                p.IntervalUnit ?? "month",
                p.RequireCreditCard ?? false))
            .OrderBy(p => p.Price)
            .ThenBy(p => p.Name, StringComparer.Ordinal)
            .ToList();
    }

    public async Task<long?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync<CustomerEnvelope>(HttpMethod.Get, "customers/lookup.json",
            $"?reference={Uri.EscapeDataString(reference)}", body: null, cancellationToken);
        return response.Status == HttpStatusCode.NotFound ? null : RequireBody(response).Customer.Id;
    }

    public async Task<long> CreateCustomerAsync(BillingCustomer customer, CancellationToken cancellationToken = default)
    {
        var request = new CreateCustomerRequest(
            new NewCustomer(customer.FirstName, customer.LastName, customer.Email, customer.Reference),
            NewUniquenessToken());

        var created = await CreateAsync<CustomerEnvelope>("customers.json", request, customer.Reference, cancellationToken);
        return created.Customer.Id;
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var subscriptions = await ListAllAsync<SubscriptionEnvelope>($"customers/{customerId}/subscriptions.json", cancellationToken);
        return subscriptions.Select(s => ToCustomerSubscription(s.Subscription)).ToList();
    }

    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync<SubscriptionEnvelope>(HttpMethod.Get, "subscriptions/lookup.json",
            $"?reference={Uri.EscapeDataString(reference)}", body: null, cancellationToken);
        return response.Status == HttpStatusCode.NotFound ? null : ToCustomerSubscription(RequireBody(response).Subscription);
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, SubscriptionPlan plan, string reference, CancellationToken cancellationToken = default)
    {
        // We don't capture cards. With automatic collection Maxio refuses to start a paid plan without
        // one, so such plans are invoiced (remittance) instead. Remittance would also let a shopper into
        // a plan that insists on a card, so for those we leave the default and let Maxio refuse.
        var collectionMethod = plan.RequiresPaymentMethod ? null : "remittance";

        var request = new CreateSubscriptionRequest(
            new NewSubscription(plan.Handle, customerId, reference, collectionMethod),
            NewUniquenessToken());

        var created = await CreateAsync<SubscriptionEnvelope>("subscriptions.json", request, reference, cancellationToken);
        return ToCustomerSubscription(created.Subscription);
    }

    private async Task<string?> GetSiteCurrencyAsync(CancellationToken cancellationToken)
    {
        var cacheKey = $"maxio-currency-{_options.GetBaseAddress()}";
        if (_cache.TryGetValue(cacheKey, out string? currency))
        {
            return currency;
        }

        try
        {
            var response = await SendAsync<SiteEnvelope>(HttpMethod.Get, "site.json", query: null, body: null, cancellationToken);
            currency = response.Body?.Site?.Currency;
        }
        catch (BillingUnavailableException)
        {
            // Already logged. Plans without a currency code are still better than no plans.
        }

        if (currency is not null)
        {
            _cache.Set(cacheKey, currency, _currencyCacheDuration);
        }

        return currency;
    }

    private async Task<List<T>> ListAllAsync<T>(string path, CancellationToken cancellationToken)
    {
        var items = new List<T>();
        for (var page = 1; ; page++)
        {
            var response = await SendAsync<List<T>>(HttpMethod.Get, path, $"?page={page}&per_page={PageSize}", body: null, cancellationToken);
            var pageItems = RequireBody(response);
            items.AddRange(pageItems);
            if (pageItems.Count < PageSize)
            {
                return items;
            }
        }
    }

    private async Task<T> CreateAsync<T>(string path, object request, string reference, CancellationToken cancellationToken) where T : class
    {
        var response = await SendAsync<T>(HttpMethod.Post, path, query: null, request, cancellationToken);

        // 409: our uniqueness token was seen before, i.e. an attempt that looked failed did get through.
        // 422 "Reference: must be unique": the record exists, or is being created right now.
        if (response.Status == HttpStatusCode.Conflict ||
            (response.Status == HttpStatusCode.UnprocessableEntity &&
             response.Errors.Any(e => e.StartsWith("Reference:", StringComparison.OrdinalIgnoreCase))))
        {
            throw new BillingDuplicateException(reference);
        }

        if (response.Status == HttpStatusCode.UnprocessableEntity)
        {
            _logger.LogWarning("Maxio rejected POST {Path}: {Errors}", path, string.Join(" ", response.Errors));
            throw new BillingRequestRejectedException(response.Errors);
        }

        return RequireBody(response);
    }

    /// <summary>
    /// Sends a request, retrying transient failures. Retrying a POST is safe because its body carries a uniqueness token.
    /// Returns 2xx, 404, 409 and 422 responses for the caller to interpret; anything else throws.
    /// </summary>
    private async Task<MaxioResponse<T>> SendAsync<T>(HttpMethod method, string path, string? query, object? body, CancellationToken cancellationToken) where T : class
    {
        if (_options.Validate() is { } problem)
        {
            _logger.LogError("Maxio billing is not configured: {Problem}", problem);
            throw new BillingUnavailableException();
        }

        for (var attempt = 1; ; attempt++)
        {
            string failure;
            Exception? exception = null;
            try
            {
                using var request = CreateRequest(method, path + query, body);
                using var response = await _httpClient.SendAsync(request, cancellationToken);

                if (response.IsSuccessStatusCode)
                {
                    var content = await response.Content.ReadFromJsonAsync<T>(_jsonOptions, cancellationToken);
                    return new MaxioResponse<T>(response.StatusCode, content, Array.Empty<string>());
                }

                if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
                {
                    var errors = ParseErrors(await response.Content.ReadAsStringAsync(cancellationToken));
                    return new MaxioResponse<T>(response.StatusCode, null, errors);
                }

                failure = $"HTTP {(int)response.StatusCode}";

                // Maxio asks callers to back off for minutes after a 429, so retrying here would only do harm.
                if ((int)response.StatusCode < 500 && response.StatusCode != HttpStatusCode.RequestTimeout)
                {
                    _logger.LogError("Maxio {Method} {Path} failed: {Failure}", method, path, failure);
                    throw new BillingUnavailableException();
                }
            }
            catch (HttpRequestException ex)
            {
                failure = "connection failure";
                exception = ex;
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                failure = "timeout";
                exception = ex;
            }
            catch (JsonException ex)
            {
                _logger.LogError(ex, "Maxio {Method} {Path} returned an unreadable response.", method, path);
                throw new BillingUnavailableException(ex);
            }

            if (attempt == MaxAttempts)
            {
                _logger.LogError(exception, "Maxio {Method} {Path} failed after {Attempts} attempts: {Failure}", method, path, attempt, failure);
                throw new BillingUnavailableException(exception);
            }

            _logger.LogWarning("Maxio {Method} {Path} failed on attempt {Attempt}, retrying: {Failure}", method, path, attempt, failure);
            await Task.Delay(TimeSpan.FromMilliseconds(250 * (1 << attempt) + Random.Shared.Next(250)), _timeProvider, cancellationToken);
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string pathAndQuery, object? body)
    {
        var request = new HttpRequestMessage(method, $"{_options.GetBaseAddress().TrimEnd('/')}/{pathAndQuery}");
        // HTTP Basic: the API key is the user name, the password is a literal "X".
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:X")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: _jsonOptions);
        }

        return request;
    }

    // Reads both documented shapes: {"errors": ["..."]} and {"errors": {"field": "..."}}.
    private static IReadOnlyList<string> ParseErrors(string content)
    {
        try
        {
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("errors", out var errors))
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
            return Array.Empty<string>(); // e.g. the empty body of a 404
        }
    }

    // For calls where 404, 409 and 422 have no meaning of their own, e.g. an unknown product family or a blocked account.
    private T RequireBody<T>(MaxioResponse<T> response) where T : class
    {
        if (response.Body is null)
        {
            _logger.LogError("Unexpected response from Maxio while reading {Type}: HTTP {Status} {Errors}",
                typeof(T).Name, (int)response.Status, string.Join(" ", response.Errors));
            throw new BillingUnavailableException();
        }

        return response.Body;
    }

    private static CustomerSubscription ToCustomerSubscription(MaxioSubscription subscription) => new()
    {
        Id = subscription.Id,
        Reference = subscription.Reference,
        PlanHandle = subscription.Product?.Handle,
        PlanName = subscription.Product?.Name,
        // What this subscriber pays, which can differ from the plan's current price.
        Price = FromCents(subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0),
        Currency = subscription.Currency,
        Interval = subscription.Product?.Interval,
        IntervalUnit = subscription.Product?.IntervalUnit,
        State = subscription.State ?? "unknown",
        CreatedAt = subscription.CreatedAt,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        NextAssessmentAt = subscription.NextAssessmentAt,
        CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false
    };

    private static decimal FromCents(long cents) => cents / 100m;

    // Random per create, not derived from the reference: a rejected request uses its token up for an hour,
    // which would block a legitimate second try.
    private static string NewUniquenessToken() => Guid.NewGuid().ToString();

    private record MaxioResponse<T>(HttpStatusCode Status, T? Body, IReadOnlyList<string> Errors) where T : class;
}

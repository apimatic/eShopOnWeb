using System;
using System.Collections.Generic;
using System.IO;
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

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// <see cref="IBillingGateway"/> over the Maxio Advanced Billing REST API.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PAGE_SIZE = 200; // the maximum Maxio allows
    private const int MAX_PAGES = 50;
    private const int MAX_READ_ATTEMPTS = 3;

    // Shoppers subscribe without a payment profile, so Maxio must invoice them: it refuses to create an
    // "automatic" subscription with an amount due when there is no payment method on file to charge.
    private const string COLLECTION_METHOD = "remittance";

    // Maxio requires a last name but eShopOnWeb does not collect one.
    private const string CUSTOMER_LAST_NAME = "(eShopOnWeb)";

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    private readonly IOptions<MaxioSettings> _options;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient http, IOptions<MaxioSettings> options, IMemoryCache cache, ILogger<MaxioBillingGateway> logger)
    {
        _http = http;
        _options = options;
        _cache = cache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var family = Uri.EscapeDataString(GetSettings().ProductFamilyHandle.Trim());
        var products = new List<MaxioProduct>();

        for (var page = 1; page <= MAX_PAGES; page++)
        {
            var batch = await GetAsync<List<MaxioProductEnvelope>>(
                $"product_families/handle:{family}/products.json?page={page}&per_page={PAGE_SIZE}", cancellationToken);
            if (batch is null)
            {
                _logger.LogError("Maxio has no product family with the handle configured in Maxio:ProductFamilyHandle");
                throw new BillingUnavailableException();
            }

            products.AddRange(batch.Where(e => e.Product is not null).Select(e => e.Product!));
            if (batch.Count < PAGE_SIZE)
            {
                break;
            }
        }

        var currency = await GetSiteCurrencyAsync(cancellationToken);

        return products
            .Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
            .OrderBy(p => p.PriceInCents)
            .Select(p => new SubscriptionPlan(
                p.Handle!,
                p.Name ?? p.Handle!,
                p.Description,
                ToAmount(p.PriceInCents),
                currency,
                p.Interval,
                p.IntervalUnit ?? string.Empty,
                p.RequireCreditCard))
            .ToList();
    }

    public async Task<long?> FindCustomerIdAsync(string customerReference, CancellationToken cancellationToken)
    {
        var found = await GetAsync<MaxioCustomerEnvelope>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(customerReference)}", cancellationToken);
        return found?.Customer?.Id;
    }

    public async Task<long> CreateCustomerAsync(Subscriber subscriber, string customerReference, CancellationToken cancellationToken)
    {
        var firstName = subscriber.UserName.Split('@')[0];
        var request = new MaxioCreateCustomerRequest(
            new MaxioNewCustomer(
                string.IsNullOrWhiteSpace(firstName) ? subscriber.UserName : firstName,
                CUSTOMER_LAST_NAME,
                subscriber.Email,
                customerReference),
            NewUniquenessToken());

        var created = await PostAsync<MaxioCreateCustomerRequest, MaxioCustomerEnvelope>("customers.json", request, cancellationToken);
        return created.Customer?.Id ?? throw new BillingOutcomeUnknownException();
    }

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var subscriptions = await GetAsync<List<MaxioSubscriptionEnvelope>>($"customers/{customerId}/subscriptions.json", cancellationToken);
        return subscriptions?.Where(e => e.Subscription is not null).Select(e => ToSubscription(e.Subscription!)).ToList()
            ?? new List<Subscription>();
    }

    public async Task<Subscription?> FindSubscriptionAsync(string subscriptionReference, CancellationToken cancellationToken)
    {
        var found = await GetAsync<MaxioSubscriptionEnvelope>(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(subscriptionReference)}", cancellationToken);
        return found?.Subscription is null ? null : ToSubscription(found.Subscription);
    }

    public async Task<Subscription> CreateSubscriptionAsync(long customerId, string planHandle, string subscriptionReference, CancellationToken cancellationToken)
    {
        var request = new MaxioCreateSubscriptionRequest(
            new MaxioNewSubscription(planHandle, customerId, subscriptionReference, COLLECTION_METHOD),
            NewUniquenessToken());

        var created = await PostAsync<MaxioCreateSubscriptionRequest, MaxioSubscriptionEnvelope>("subscriptions.json", request, cancellationToken);
        return created.Subscription is null ? throw new BillingOutcomeUnknownException() : ToSubscription(created.Subscription);
    }

    /// <summary>Products carry no currency; it is a property of the site. Plans remain usable without it.</summary>
    private async Task<string?> GetSiteCurrencyAsync(CancellationToken cancellationToken)
    {
        var cacheKey = $"maxio-site-currency:{GetSettings().GetBaseAddress()}";
        if (_cache.TryGetValue(cacheKey, out string? currency))
        {
            return currency;
        }

        try
        {
            currency = (await GetAsync<MaxioSiteEnvelope>("site.json", cancellationToken))?.Site?.Currency;
        }
        catch (BillingUnavailableException)
        {
            return null; // already logged
        }

        if (currency is not null)
        {
            _cache.Set(cacheKey, currency, TimeSpan.FromHours(1));
        }

        return currency;
    }

    /// <summary>Performs an idempotent read, retrying transient failures. Returns null on 404.</summary>
    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        for (var attempt = 1; ; attempt++)
        {
            Exception? failure = null;
            HttpStatusCode? status = null;
            try
            {
                using var request = CreateRequest(HttpMethod.Get, path);
                using var response = await _http.SendAsync(request, cancellationToken);
                status = response.StatusCode;

                if (response.IsSuccessStatusCode)
                {
                    return await response.Content.ReadFromJsonAsync<T>(_json, cancellationToken)
                        ?? throw new JsonException("The response body was null.");
                }

                if (status == HttpStatusCode.NotFound)
                {
                    return null;
                }
            }
            catch (Exception ex) when (IsTransportFailure(ex, cancellationToken))
            {
                failure = ex;
            }

            // A timeout has already cost the caller enough, and throttling calls for backing off, not retrying.
            var isTransient = failure is HttpRequestException or IOException || (failure is null && status >= HttpStatusCode.InternalServerError);
            if (!isTransient || attempt == MAX_READ_ATTEMPTS)
            {
                _logger.LogError(failure, "Maxio GET {Path} failed with status {Status} after {Attempts} attempt(s)", WithoutQuery(path), (int?)status, attempt);
                throw new BillingUnavailableException(innerException: failure);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt), cancellationToken);
        }
    }

    /// <summary>
    /// Performs a create. Never retried here: when the outcome is unclear the caller must first look for the
    /// record by its reference.
    /// </summary>
    private async Task<TResponse> PostAsync<TRequest, TResponse>(string path, TRequest body, CancellationToken cancellationToken) where TResponse : class
    {
        try
        {
            using var request = CreateRequest(HttpMethod.Post, path);
            request.Content = JsonContent.Create(body, options: _json);
            using var response = await _http.SendAsync(request, cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<TResponse>(_json, cancellationToken)
                    ?? throw new JsonException("The response body was null.");
            }

            switch (response.StatusCode)
            {
                case HttpStatusCode.UnprocessableEntity:
                    var errors = ReadErrors(await response.Content.ReadAsStringAsync(cancellationToken));
                    _logger.LogWarning("Maxio POST {Path} was rejected: {Errors}", path, string.Join(" ", errors));
                    throw new BillingRejectedException(errors);
                case HttpStatusCode.Conflict:
                    _logger.LogWarning("Maxio POST {Path} was refused as a duplicate submission", path);
                    throw new BillingConflictException();
                case HttpStatusCode.RequestTimeout:
                case >= HttpStatusCode.InternalServerError:
                    _logger.LogError("Maxio POST {Path} failed with status {Status}; outcome unknown", path, (int)response.StatusCode);
                    throw new BillingOutcomeUnknownException();
                default: // 401, 403, 404, 429, ...: not processed
                    _logger.LogError("Maxio POST {Path} failed with status {Status}", path, (int)response.StatusCode);
                    throw new BillingUnavailableException();
            }
        }
        catch (Exception ex) when (IsTransportFailure(ex, cancellationToken))
        {
            _logger.LogError(ex, "Maxio POST {Path} failed; outcome unknown", path);
            throw new BillingOutcomeUnknownException(ex);
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string path)
    {
        var settings = GetSettings();
        var request = new HttpRequestMessage(method, new Uri(settings.GetBaseAddress(), path));
        // HTTP Basic: the API key is the user name and the password is a literal "X".
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey.Trim()}:X")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    /// <summary>
    /// Settings are validated on use, not at startup, so that a deployment without billing still serves the shop.
    /// </summary>
    private MaxioSettings GetSettings()
    {
        try
        {
            return _options.Value;
        }
        catch (OptionsValidationException ex)
        {
            _logger.LogError("Billing is not configured: {Failures}", string.Join(" ", ex.Failures));
            throw new BillingUnavailableException("The billing service is not configured.", ex);
        }
    }

    /// <summary>Connection failures, timeouts and unreadable bodies - but not the caller giving up.</summary>
    private static bool IsTransportFailure(Exception ex, CancellationToken cancellationToken)
        => ex is HttpRequestException or IOException or JsonException or NotSupportedException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    /// <summary>Maxio reports errors as a list of strings, or for some endpoints as an object of field to message(s).</summary>
    private static IReadOnlyCollection<string> ReadErrors(string body)
    {
        var errors = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("errors", out var element))
            {
                Collect(element);
            }
        }
        catch (JsonException)
        {
            // No usable detail; the caller falls back to a generic message.
        }

        return errors;

        void Collect(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    errors.Add(element.GetString()!);
                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray())
                    {
                        Collect(item);
                    }
                    break;
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject())
                    {
                        Collect(property.Value);
                    }
                    break;
            }
        }
    }

    private static Subscription ToSubscription(MaxioSubscription s) => new()
    {
        Id = s.Id,
        Reference = s.Reference,
        State = s.State ?? "unknown",
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        // The subscription's own price: the plan's may have changed since signup.
        Price = ToAmount(s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0),
        Currency = s.Currency,
        Interval = s.Product?.Interval,
        IntervalUnit = s.Product?.IntervalUnit,
        CreatedAt = s.CreatedAt,
        CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
        NextAssessmentAt = s.NextAssessmentAt,
        CancelAtEndOfPeriod = s.CancelAtEndOfPeriod ?? false
    };

    private static decimal ToAmount(long cents) => cents / 100m;

    private static string NewUniquenessToken() => Guid.NewGuid().ToString();

    private static string WithoutQuery(string path) => path.Split('?')[0];
}

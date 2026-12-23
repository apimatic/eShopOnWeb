using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// <see cref="ISubscriptionBillingGateway"/> over the Maxio Advanced Billing REST API.
/// </summary>
/// <remarks>
/// Endpoints used (paths per the official API reference / SDK, confirmed against a sandbox site):
/// <list type="bullet">
/// <item><c>GET  /product_families/handle:{handle}/products.json</c> — list plans</item>
/// <item><c>GET  /site.json</c> — site currency (best effort)</item>
/// <item><c>GET  /customers/lookup.json?reference=</c> — find customer by our buyer id (404 = none)</item>
/// <item><c>POST /customers.json</c> — create customer (422 when the reference is taken)</item>
/// <item><c>GET  /customers/{id}/subscriptions.json</c> — a customer's subscriptions</item>
/// <item><c>GET  /subscriptions/lookup.json?reference=</c> — find subscription by reference (404 = none)</item>
/// <item><c>POST /subscriptions.json</c> — create subscription (422 with an <c>errors</c> array on refusal)</item>
/// </list>
/// Authentication is HTTP Basic with the API key as user name and <c>x</c> as password.
/// </remarks>
public sealed class MaxioBillingGateway : ISubscriptionBillingGateway
{
    public const string HttpClientName = "MaxioAdvancedBilling";

    public const string UnavailableMessage = "Subscription billing is temporarily unavailable. Please try again shortly.";
    public const string NotConfiguredMessage = "Subscription billing is not configured.";

    private const int PageSize = 200; // Maxio caps per_page at 200.
    private const int MaxPages = 50;

    // A plan lookup that misses the cache may refresh it, but at most this often, so requests for
    // unknown handles cannot be used to hammer Maxio.
    private static readonly TimeSpan _missRefreshInterval = TimeSpan.FromSeconds(5);

    private static readonly JsonSerializerOptions _json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    private readonly HttpClient _http;
    private readonly IOptionsMonitor<MaxioOptions> _options;
    private readonly MaxioPlanCatalogCache _planCache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient http,
        IOptionsMonitor<MaxioOptions> options,
        MaxioPlanCatalogCache planCache,
        ILogger<MaxioBillingGateway> logger)
    {
        _http = http;
        _options = options;
        _planCache = planCache;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var options = GetValidatedOptions();
        return GetPlansAsync(options, TimeSpan.FromSeconds(Math.Max(0, options.PlanCacheSeconds)), cancellationToken);
    }

    public async Task<SubscriptionPlan?> FindPlanAsync(string planHandle, CancellationToken cancellationToken = default)
    {
        var options = GetValidatedOptions();
        var cacheLifetime = TimeSpan.FromSeconds(Math.Max(0, options.PlanCacheSeconds));

        var plan = Find(await GetPlansAsync(options, cacheLifetime, cancellationToken));
        if (plan is null && cacheLifetime > _missRefreshInterval)
        {
            // The plan may have been added since the catalog was cached.
            plan = Find(await GetPlansAsync(options, _missRefreshInterval, cancellationToken));
        }

        return plan;

        SubscriptionPlan? Find(IReadOnlyList<SubscriptionPlan> plans)
            => plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", body: null, cancellationToken);

        return response.StatusCode switch
        {
            HttpStatusCode.OK => ToCustomer(Parse<MaxioCustomerEnvelope>(response).Customer, response),
            HttpStatusCode.NotFound => null,
            _ => throw Unexpected(response)
        };
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default)
    {
        var request = new MaxioCreateCustomerRequest
        {
            Customer = new MaxioCreateCustomer
            {
                FirstName = customer.FirstName,
                LastName = customer.LastName,
                Email = customer.Email,
                Reference = customer.Reference
            }
        };

        var response = await SendAsync(HttpMethod.Post, "customers.json", request, cancellationToken);
        if (response.IsSuccess)
        {
            return ToCustomer(Parse<MaxioCustomerEnvelope>(response).Customer, response);
        }

        throw response.StatusCode == HttpStatusCode.UnprocessableEntity
            ? new BillingRequestRejectedException(ParseErrors(response))
            : Unexpected(response);
    }

    public async Task<IReadOnlyList<BillingSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var subscriptions = new List<BillingSubscription>();
        var seen = new HashSet<long>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var response = await SendAsync(HttpMethod.Get,
                $"customers/{customerId}/subscriptions.json?per_page={PageSize}&page={page}", body: null, cancellationToken);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                break; // The customer no longer exists, so it has no subscriptions.
            }

            if (response.StatusCode != HttpStatusCode.OK)
            {
                throw Unexpected(response);
            }

            var items = Parse<List<MaxioSubscriptionEnvelope>>(response);
            var added = 0;
            foreach (var item in items)
            {
                var subscription = ToSubscription(item.Subscription, response);
                if (seen.Add(subscription.Id))
                {
                    subscriptions.Add(subscription);
                    added++;
                }
            }

            // Stop on a short page, or when a page brought nothing new (paging not honoured).
            if (items.Count < PageSize || added == 0)
            {
                break;
            }
        }

        return subscriptions;
    }

    public async Task<BillingSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(HttpMethod.Get,
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", body: null, cancellationToken);

        return response.StatusCode switch
        {
            HttpStatusCode.OK => ToSubscription(Parse<MaxioSubscriptionEnvelope>(response).Subscription, response),
            HttpStatusCode.NotFound => null,
            _ => throw Unexpected(response)
        };
    }

    public async Task<BillingSubscription> CreateSubscriptionAsync(NewBillingSubscription subscription, CancellationToken cancellationToken = default)
    {
        var options = GetValidatedOptions();
        var request = new MaxioCreateSubscriptionRequest
        {
            Subscription = new MaxioCreateSubscription
            {
                ProductHandle = subscription.PlanHandle,
                CustomerId = subscription.CustomerId,
                Reference = subscription.Reference,
                PaymentCollectionMethod = string.IsNullOrWhiteSpace(options.PaymentCollectionMethod)
                    ? null
                    : options.PaymentCollectionMethod.Trim()
            }
        };

        var response = await SendAsync(HttpMethod.Post, "subscriptions.json", request, cancellationToken);
        if (response.IsSuccess)
        {
            return ToSubscription(Parse<MaxioSubscriptionEnvelope>(response).Subscription, response);
        }

        throw response.StatusCode == HttpStatusCode.UnprocessableEntity
            ? new BillingRequestRejectedException(ParseErrors(response))
            : Unexpected(response);
    }

    private Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(MaxioOptions options, TimeSpan maxAge, CancellationToken cancellationToken)
    {
        var familyHandle = options.ProductFamilyHandle!.Trim();
        var cacheKey = $"{options.ResolveBaseAddress()}|{familyHandle}";
        return _planCache.GetAsync(cacheKey, maxAge, ct => LoadPlansAsync(familyHandle, ct), cancellationToken);
    }

    private async Task<IReadOnlyList<SubscriptionPlan>> LoadPlansAsync(string familyHandle, CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var page = 1; page <= MaxPages; page++)
        {
            var response = await SendAsync(HttpMethod.Get,
                $"product_families/handle:{Uri.EscapeDataString(familyHandle)}/products.json?per_page={PageSize}&page={page}",
                body: null, cancellationToken);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                _logger.LogError("Maxio product family '{ProductFamilyHandle}' was not found. Check {Setting}.",
                    familyHandle, $"{MaxioOptions.SectionName}:{nameof(MaxioOptions.ProductFamilyHandle)}");
                throw new BillingNotConfiguredException(NotConfiguredMessage);
            }

            if (response.StatusCode != HttpStatusCode.OK)
            {
                throw Unexpected(response);
            }

            var items = Parse<List<MaxioProductEnvelope>>(response);
            var added = 0;
            foreach (var product in items.Select(i => i.Product))
            {
                if (product is { Handle.Length: > 0, ArchivedAt: null } && seen.Add(product.Handle))
                {
                    products.Add(product);
                    added++;
                }
            }

            if (items.Count < PageSize || added == 0)
            {
                break;
            }
        }

        var currency = products.Count > 0 ? await TryGetSiteCurrencyAsync(cancellationToken) : null;

        return products
            .Select(p => new SubscriptionPlan
            {
                Handle = p.Handle!,
                Name = string.IsNullOrWhiteSpace(p.Name) ? p.Handle! : p.Name,
                Description = string.IsNullOrWhiteSpace(p.Description) ? null : p.Description,
                PriceInCents = p.PriceInCents ?? 0,
                Currency = currency,
                Interval = p.Interval ?? 1,
                IntervalUnit = p.IntervalUnit,
                InitialChargeInCents = p.InitialChargeInCents,
                TrialPriceInCents = p.TrialPriceInCents,
                TrialInterval = p.TrialInterval,
                TrialIntervalUnit = p.TrialInterval is null ? null : p.TrialIntervalUnit,
                RequiresPaymentMethod = p.RequireCreditCard == true
            })
            .OrderBy(p => p.PriceInCents)
            .ThenBy(p => p.Handle, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Product prices are quoted in the site's currency, which products do not carry themselves.
    /// It is presentation data, so a failure here must not take the plan list down with it.
    /// </summary>
    private async Task<string?> TryGetSiteCurrencyAsync(CancellationToken cancellationToken)
    {
        try
        {
            var response = await SendAsync(HttpMethod.Get, "site.json", body: null, cancellationToken);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                return Parse<MaxioSiteEnvelope>(response).Site?.Currency;
            }

            _logger.LogWarning("Could not read the Maxio site currency (HTTP {StatusCode}); plans are listed without one.",
                (int)response.StatusCode);
        }
        catch (BillingUnavailableException ex)
        {
            _logger.LogWarning(ex, "Could not read the Maxio site currency; plans are listed without one.");
        }

        return null;
    }

    private MaxioOptions GetValidatedOptions()
    {
        var options = _options.CurrentValue;
        var problems = options.Validate();
        if (problems.Count > 0)
        {
            _logger.LogError("Maxio billing is not configured: {Problems}", string.Join(" ", problems));
            throw new BillingNotConfiguredException(NotConfiguredMessage);
        }

        return options;
    }

    private async Task<MaxioResponse> SendAsync(HttpMethod method, string relativeUri, object? body, CancellationToken cancellationToken)
    {
        var options = GetValidatedOptions();

        // Logged without the query string: lookups carry the buyer id (an email address) there.
        var path = "/" + relativeUri.Split('?')[0];

        using var request = new HttpRequestMessage(method, options.ResolveBaseAddress() + relativeUri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey!.Trim()}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body, body.GetType(), _json), Encoding.UTF8, "application/json");
        }

        var started = Stopwatch.GetTimestamp();
        HttpStatusCode statusCode;
        string content;
        try
        {
            using var response = await _http.SendAsync(request, cancellationToken);
            statusCode = response.StatusCode;
            content = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception ex) when (IsTransportFailure(ex, cancellationToken))
        {
            _logger.LogError(ex, "Maxio {Method} {Path} failed after {ElapsedMs} ms: {Reason}",
                method, path, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, ex.GetType().Name);
            throw new BillingUnavailableException(UnavailableMessage, ex);
        }

        var status = (int)statusCode;
        _logger.LogInformation("Maxio {Method} {Path} responded {StatusCode} in {ElapsedMs} ms",
            method, path, status, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);

        if (statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            _logger.LogError("Maxio rejected the API credentials (HTTP {StatusCode}). Check {ApiKeySetting} and the site address.",
                status, $"{MaxioOptions.SectionName}:{nameof(MaxioOptions.ApiKey)}");
            throw new BillingUnavailableException(UnavailableMessage);
        }

        if (status >= 500 || statusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout)
        {
            _logger.LogError("Maxio {Method} {Path} failed with HTTP {StatusCode}.", method, path, status);
            throw new BillingUnavailableException(UnavailableMessage);
        }

        return new MaxioResponse(method, path, statusCode, content);
    }

    private static bool IsTransportFailure(Exception exception, CancellationToken cancellationToken) => exception switch
    {
        // Our own caller gave up: let the cancellation propagate untouched.
        OperationCanceledException => !cancellationToken.IsCancellationRequested,
        // Connection failures, and the resilience pipeline's timeout / open circuit / rate limiter.
        HttpRequestException or IOException or ExecutionRejectedException => true,
        _ => false
    };

    private T Parse<T>(MaxioResponse response) where T : class
    {
        try
        {
            var value = JsonSerializer.Deserialize<T>(response.Content, _json);
            if (value is not null)
            {
                return value;
            }
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Maxio {Method} {Path} returned a body that is not the expected JSON.", response.Method, response.Path);
            throw new BillingUnavailableException(UnavailableMessage, ex);
        }

        _logger.LogError("Maxio {Method} {Path} returned an empty body.", response.Method, response.Path);
        throw new BillingUnavailableException(UnavailableMessage);
    }

    /// <summary>Reads Maxio's 422 body: <c>{"errors": ["...", ...]}</c> (an object of lists is tolerated too).</summary>
    private static IReadOnlyList<string> ParseErrors(MaxioResponse response)
    {
        var errors = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(response.Content);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("errors", out var element))
            {
                Collect(element, prefix: null);
            }
        }
        catch (JsonException)
        {
            // Fall through to the generic message.
        }

        return errors;

        void Collect(JsonElement element, string? prefix)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    var text = element.GetString();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        errors.Add(prefix is null ? text : $"{prefix}: {text}");
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray())
                    {
                        Collect(item, prefix);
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

    private BillingUnavailableException Unexpected(MaxioResponse response)
    {
        _logger.LogError("Maxio {Method} {Path} returned unexpected HTTP {StatusCode}.",
            response.Method, response.Path, (int)response.StatusCode);
        return new BillingUnavailableException(UnavailableMessage);
    }

    private BillingCustomer ToCustomer(MaxioCustomer? customer, MaxioResponse response)
    {
        if (customer?.Id is not { } id)
        {
            _logger.LogError("Maxio {Method} {Path} returned no customer id.", response.Method, response.Path);
            throw new BillingUnavailableException(UnavailableMessage);
        }

        return new BillingCustomer(id, customer.Reference, customer.Email);
    }

    private BillingSubscription ToSubscription(MaxioSubscription? subscription, MaxioResponse response)
    {
        if (subscription?.Id is not { } id)
        {
            _logger.LogError("Maxio {Method} {Path} returned no subscription id.", response.Method, response.Path);
            throw new BillingUnavailableException(UnavailableMessage);
        }

        var state = string.IsNullOrWhiteSpace(subscription.State) ? "unknown" : subscription.State;
        var ended = SubscriptionStates.IsEnded(state);

        return new BillingSubscription
        {
            Id = id,
            State = state,
            CustomerId = subscription.Customer?.Id,
            Reference = subscription.Reference,
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name,
            PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
            Currency = subscription.Currency,
            Interval = subscription.Product?.Interval,
            IntervalUnit = subscription.Product?.IntervalUnit,
            PaymentCollectionMethod = subscription.PaymentCollectionMethod,
            BalanceInCents = subscription.BalanceInCents,
            // next_assessment_at is when Maxio next attempts to bill; an ended subscription has none.
            NextBillingAt = ended ? null : Utc(subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt),
            CurrentPeriodStartedAt = Utc(subscription.CurrentPeriodStartedAt),
            CurrentPeriodEndsAt = Utc(subscription.CurrentPeriodEndsAt),
            ActivatedAt = Utc(subscription.ActivatedAt),
            CanceledAt = Utc(subscription.CanceledAt),
            CreatedAt = Utc(subscription.CreatedAt)
        };
    }

    // Maxio reports timestamps in the site's time zone; normalise so API consumers always get UTC.
    private static DateTimeOffset? Utc(DateTimeOffset? value) => value?.ToUniversalTime();

    private sealed record MaxioResponse(HttpMethod Method, string Path, HttpStatusCode StatusCode, string Content)
    {
        public bool IsSuccess => (int)StatusCode is >= 200 and <= 299;
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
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
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// <see cref="IBillingGateway"/> backed by the Maxio Advanced Billing REST API.
/// </summary>
/// <remarks>
/// Behaviour that follows directly from Maxio's API rules:
/// <list type="bullet">
/// <item>HTTP Basic authentication, API key as user name and <c>x</c> as password, JSON in and out.</item>
/// <item>Catalog entities are addressed by handle - numeric ids change when a site is re-seeded.</item>
/// <item>At most <see cref="MaxioOptions.MaxConcurrentRequests"/> requests are in flight (Maxio limits concurrency, not rate).</item>
/// <item>Reads are retried on transient failures; writes never are - a timed-out write may have been applied.</item>
/// <item>429 is not retried in-line: Maxio asks clients to back off for minutes, so the caller is told to retry later.</item>
/// <item>Subscription creation carries a <c>uniqueness_token</c>; a 409 means "duplicate of a recent request".</item>
/// </list>
/// </remarks>
public sealed class MaxioBillingGateway : IBillingGateway
{
    internal const int PageSize = 200;
    private const int MaxPages = 50;
    private const int MaxRelayedErrors = 5;
    private const int MaxRelayedErrorLength = 300;
    private static readonly TimeSpan _defaultThrottleBackoff = TimeSpan.FromSeconds(60);

    private static readonly JsonSerializerOptions _json = new()
    {
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly IOptionsMonitor<MaxioOptions> _options;
    private readonly MaxioRequestGate _gate;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient httpClient, IOptionsMonitor<MaxioOptions> options, MaxioRequestGate gate,
        IMemoryCache cache, ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _options = options;
        _gate = gate;
        _cache = cache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var options = GetUsableOptions();
        var family = options.ProductFamilyHandle!.Trim();
        var cacheKey = $"maxio:plans:{options.ResolveBaseUrl()}:{family}";

        if (options.PlanCacheSeconds > 0 && _cache.TryGetValue(cacheKey, out IReadOnlyList<SubscriptionPlan>? cached) && cached is not null)
        {
            return cached;
        }

        // GET /product_families/{product_family_id}/products.json - the id segment accepts the
        // family handle prefixed with "handle:". Archived products are excluded by default.
        var path = $"product_families/handle:{Uri.EscapeDataString(family)}/products.json";
        var products = await GetAllPagesAsync<MaxioProductEnvelope>(options, path, e => e.Product?.Id, cancellationToken);
        if (products is null)
        {
            throw new BillingNotConfiguredException(
                $"The product family configured in {MaxioOptions.SectionName}:{nameof(MaxioOptions.ProductFamilyHandle)} does not exist on the billing site.");
        }

        IReadOnlyList<SubscriptionPlan> plans = products
            .Select(e => e.Product)
            .Where(p => p is not null && !string.IsNullOrWhiteSpace(p.Handle) && string.IsNullOrEmpty(p.ArchivedAt))
            .Select(p => ToPlan(p!))
            .OrderBy(p => p.PriceInCents)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (options.PlanCacheSeconds > 0)
        {
            _cache.Set(cacheKey, plans, TimeSpan.FromSeconds(options.PlanCacheSeconds));
        }

        return plans;
    }

    public async Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var options = GetUsableOptions();

        // GET /customers/lookup.json?reference= - 404 when no customer carries the reference.
        var response = await SendAsync(options, HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", body: null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        return ToCustomer(Deserialize<MaxioCustomerEnvelope>(response).Customer);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default)
    {
        var options = GetUsableOptions();

        // POST /customers.json - Maxio allows only one customer per reference value.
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

        var response = await SendAsync(options, HttpMethod.Post, "customers.json", request, cancellationToken);
        EnsureFound(response, "create a customer");
        return ToCustomer(Deserialize<MaxioCustomerEnvelope>(response).Customer);
    }

    public async Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(string customerId, CancellationToken cancellationToken = default)
    {
        var options = GetUsableOptions();

        // GET /customers/{customer_id}/subscriptions.json
        var path = $"customers/{Uri.EscapeDataString(customerId)}/subscriptions.json";
        var subscriptions = await GetAllPagesAsync<MaxioSubscriptionEnvelope>(options, path, e => e.Subscription?.Id, cancellationToken);
        if (subscriptions is null)
        {
            // The customer vanished between lookup and listing (deleted in Maxio): nothing to list.
            return Array.Empty<BillingSubscription>();
        }

        return subscriptions
            .Where(e => e.Subscription is not null)
            .Select(e => ToSubscription(e.Subscription))
            .ToList();
    }

    public async Task<BillingSubscription?> GetSubscriptionAsync(string subscriptionId, CancellationToken cancellationToken = default)
    {
        var options = GetUsableOptions();

        // GET /subscriptions/{subscription_id}.json
        var response = await SendAsync(options, HttpMethod.Get,
            $"subscriptions/{Uri.EscapeDataString(subscriptionId)}.json", body: null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        return ToSubscription(Deserialize<MaxioSubscriptionEnvelope>(response).Subscription);
    }

    public async Task<BillingSubscription> CreateSubscriptionAsync(string customerReference, string planHandle, string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        var options = GetUsableOptions();

        // POST /subscriptions.json - product by handle, existing customer by reference. No payment
        // details are sent: card data never passes through eShopOnWeb, so only plans that do not
        // require a payment method at signup can be bought this way (Maxio answers 422 otherwise),
        // and the subscription is billed by invoice (payment_collection_method) unless configured
        // differently.
        var collectionMethod = options.PaymentCollectionMethod?.Trim();
        var request = new MaxioCreateSubscriptionRequest
        {
            Subscription = new MaxioCreateSubscription
            {
                ProductHandle = planHandle,
                CustomerReference = customerReference,
                PaymentCollectionMethod = string.IsNullOrEmpty(collectionMethod) ? null : collectionMethod
            },
            UniquenessToken = idempotencyKey
        };

        var response = await SendAsync(options, HttpMethod.Post, "subscriptions.json", request, cancellationToken);
        EnsureFound(response, "create a subscription");
        return ToSubscription(Deserialize<MaxioSubscriptionEnvelope>(response).Subscription);
    }

    /// <summary>
    /// Reads every page of a list endpoint (<c>page</c> / <c>per_page</c>, 200 per page at most).
    /// Returns null when the collection itself does not exist (404).
    /// </summary>
    private async Task<List<T>?> GetAllPagesAsync<T>(MaxioOptions options, string path, Func<T, string?> idOf,
        CancellationToken cancellationToken)
    {
        var all = new List<T>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        for (var page = 1; page <= MaxPages; page++)
        {
            var response = await SendAsync(options, HttpMethod.Get, $"{path}?page={page}&per_page={PageSize}", body: null, cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return page == 1 ? null : all;
            }

            var items = Deserialize<List<T>>(response);

            // Guard against an endpoint that ignores paging and returns the same items again.
            var added = 0;
            foreach (var item in items)
            {
                var id = idOf(item);
                if (id is null || seenIds.Add(id))
                {
                    all.Add(item);
                    added++;
                }
            }

            if (items.Count < PageSize || added == 0)
            {
                break;
            }
        }

        return all;
    }

    private async Task<MaxioResponse> SendAsync(MaxioOptions options, HttpMethod method, string relativeUrl, object? body,
        CancellationToken cancellationToken)
    {
        var uri = new Uri($"{options.ResolveBaseUrl()}/{relativeUrl}", UriKind.Absolute);
        var route = DescribeRoute(method, relativeUrl);
        var payload = body is null ? null : JsonSerializer.Serialize(body, body.GetType(), _json);
        var maxAttempts = method == HttpMethod.Get ? 1 + Math.Max(0, options.MaxReadRetries) : 1;
        var timeout = TimeSpan.FromSeconds(Math.Clamp(options.TimeoutSeconds, 1, 120));

        for (var attempt = 1; ; attempt++)
        {
            MaxioResponse? response = null;
            Exception? transportFailure = null;
            var stopwatch = Stopwatch.StartNew();

            await _gate.WaitAsync(cancellationToken);
            try
            {
                using var request = new HttpRequestMessage(method, uri);
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                    Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey!.Trim()}:x")));
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                if (payload is not null)
                {
                    request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
                }

                using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutSource.CancelAfter(timeout);

                using var httpResponse = await _httpClient.SendAsync(request, timeoutSource.Token);
                var content = await httpResponse.Content.ReadAsStringAsync(timeoutSource.Token);
                response = new MaxioResponse(httpResponse.StatusCode, content, GetRetryAfter(httpResponse));
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                transportFailure = new TimeoutException($"No response from the billing system within {timeout.TotalSeconds:0} seconds.");
            }
            catch (HttpRequestException ex)
            {
                transportFailure = ex;
            }
            finally
            {
                _gate.Release();
            }

            if (response is not null)
            {
                _logger.LogInformation("Maxio {Route} responded {StatusCode} in {ElapsedMs} ms (attempt {Attempt}).",
                    route, (int)response.StatusCode, stopwatch.ElapsedMilliseconds, attempt);
            }
            else
            {
                _logger.LogWarning(transportFailure, "Maxio {Route} failed in transit after {ElapsedMs} ms (attempt {Attempt}).",
                    route, stopwatch.ElapsedMilliseconds, attempt);
            }

            var transient = response is null || (int)response.StatusCode >= 500;
            if (transient && attempt < maxAttempts)
            {
                await Task.Delay(BackoffFor(attempt), cancellationToken);
                continue;
            }

            if (response is null)
            {
                throw new BillingUnavailableException("The billing system could not be reached. Please try again shortly.",
                    retryAfter: null, transportFailure);
            }

            return Classify(response, route);
        }
    }

    private MaxioResponse Classify(MaxioResponse response, string route)
    {
        var status = (int)response.StatusCode;

        if (status is >= 200 and < 300 || response.StatusCode == HttpStatusCode.NotFound)
        {
            return response;
        }

        switch (response.StatusCode)
        {
            case HttpStatusCode.Conflict:
                // Duplicate prevention: this uniqueness_token was already received in the last hour.
                throw new DuplicateBillingRequestException();

            case HttpStatusCode.UnprocessableEntity:
                var errors = ParseErrors(response.Body);
                _logger.LogWarning("Maxio {Route} rejected the request: {Errors}", route, string.Join(" | ", errors));
                throw new BillingRejectedException(errors);

            case HttpStatusCode.TooManyRequests:
                _logger.LogWarning("Maxio {Route} is throttling this site (429).", route);
                throw new BillingUnavailableException("The billing system is busy. Please try again later.",
                    response.RetryAfter ?? _defaultThrottleBackoff);

            case HttpStatusCode.Unauthorized:
            case HttpStatusCode.Forbidden:
                _logger.LogError("Maxio {Route} refused the configured credentials ({StatusCode}). Check {Section}:{Key} and the site settings.",
                    route, status, MaxioOptions.SectionName, nameof(MaxioOptions.ApiKey));
                throw new BillingGatewayException("The billing system refused the store's credentials.");
        }

        if (status >= 500)
        {
            throw new BillingUnavailableException("The billing system is temporarily unavailable. Please try again shortly.",
                response.RetryAfter);
        }

        _logger.LogError("Maxio {Route} answered with unexpected status {StatusCode}.", route, status);
        throw new BillingGatewayException($"The billing system answered with an unexpected status ({status}).");
    }

    private MaxioOptions GetUsableOptions()
    {
        var options = _options.CurrentValue;
        var problems = options.GetConfigurationProblems();
        if (problems.Count > 0)
        {
            _logger.LogError("Maxio billing is not usable: {Problems}", string.Join(" ", problems));
            throw new BillingNotConfiguredException("Subscription billing is not configured on this server.");
        }

        return options;
    }

    private static void EnsureFound(MaxioResponse response, string action)
    {
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new BillingGatewayException($"The billing system could not {action}: the endpoint or a referenced resource was not found.");
        }
    }

    private static T Deserialize<T>(MaxioResponse response) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(response.Body, _json)
                ?? throw new BillingGatewayException("The billing system returned an empty response.");
        }
        catch (JsonException ex)
        {
            throw new BillingGatewayException("The billing system returned a response that could not be read.", ex);
        }
    }

    /// <summary>
    /// Extracts messages from a Maxio error body. Documented shapes are
    /// <c>{"errors":["..."]}</c> and <c>{"errors":{"field":"message"}}</c>.
    /// </summary>
    internal static IReadOnlyList<string> ParseErrors(string? body)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(body))
        {
            return errors;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var name in new[] { "errors", "error" })
                {
                    if (document.RootElement.TryGetProperty(name, out var element))
                    {
                        Collect(element, prefix: null, errors);
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON: there is nothing safe to relay.
        }

        return errors
            .Select(e => e.Length > MaxRelayedErrorLength ? e[..MaxRelayedErrorLength] : e)
            .Take(MaxRelayedErrors)
            .ToList();
    }

    private static void Collect(JsonElement element, string? prefix, List<string> errors)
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
                    Collect(item, prefix, errors);
                }
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    Collect(property.Value, property.Name, errors);
                }
                break;
        }
    }

    private static SubscriptionPlan ToPlan(MaxioProduct product)
    {
        return new SubscriptionPlan(
            Id: product.Id ?? string.Empty,
            Handle: product.Handle!,
            Name: string.IsNullOrWhiteSpace(product.Name) ? product.Handle! : product.Name,
            Description: string.IsNullOrWhiteSpace(product.Description) ? null : product.Description,
            PriceInCents: product.PriceInCents ?? 0,
            Interval: product.Interval ?? 1,
            IntervalUnit: product.IntervalUnit ?? "month",
            TrialPriceInCents: product.TrialInterval is > 0 ? product.TrialPriceInCents ?? 0 : null,
            TrialInterval: product.TrialInterval is > 0 ? product.TrialInterval : null,
            TrialIntervalUnit: product.TrialInterval is > 0 ? product.TrialIntervalUnit : null,
            SetupFeeInCents: product.InitialChargeInCents is > 0 ? product.InitialChargeInCents : null,
            RequiresPaymentMethod: product.RequireCreditCard ?? false);
    }

    private static BillingCustomer ToCustomer(MaxioCustomer? customer)
    {
        if (customer?.Id is null)
        {
            throw new BillingGatewayException("The billing system returned a customer without an id.");
        }

        return new BillingCustomer(customer.Id, customer.Reference, customer.Email);
    }

    private static BillingSubscription ToSubscription(MaxioSubscription? subscription)
    {
        if (subscription?.Id is null)
        {
            throw new BillingGatewayException("The billing system returned a subscription without an id.");
        }

        var product = subscription.Product;
        var state = subscription.State ?? "unknown";

        // Maxio keeps the old period dates on a subscription that has ended; it will not be
        // billed again, so it has no next billing date.
        var nextBillingAt = SubscriptionStates.IsEndOfLife(state)
            ? null
            : subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt;

        return new BillingSubscription(
            Id: subscription.Id,
            State: state,
            PlanHandle: product?.Handle,
            PlanName: product?.Name,
            PriceInCents: subscription.ProductPriceInCents ?? product?.PriceInCents,
            Interval: product?.Interval,
            IntervalUnit: product?.IntervalUnit,
            Currency: subscription.Currency,
            NextBillingAt: nextBillingAt,
            CurrentPeriodStartedAt: subscription.CurrentPeriodStartedAt,
            CurrentPeriodEndsAt: subscription.CurrentPeriodEndsAt,
            ActivatedAt: subscription.ActivatedAt,
            CreatedAt: subscription.CreatedAt,
            CanceledAt: subscription.CanceledAt);
    }

    private static TimeSpan? GetRetryAfter(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is { } delta)
        {
            return delta;
        }

        if (retryAfter?.Date is { } date)
        {
            var wait = date - DateTimeOffset.UtcNow;
            return wait > TimeSpan.Zero ? wait : null;
        }

        return null;
    }

    private static TimeSpan BackoffFor(int attempt)
    {
        var baseDelayMs = 250 * Math.Pow(2, attempt - 1);
        return TimeSpan.FromMilliseconds(baseDelayMs + Random.Shared.Next(0, 150));
    }

    /// <summary>Method and path only - the query string can hold a customer reference and is never logged.</summary>
    private static string DescribeRoute(HttpMethod method, string relativeUrl)
    {
        var queryStart = relativeUrl.IndexOf('?');
        return $"{method.Method} /{(queryStart < 0 ? relativeUrl : relativeUrl[..queryStart])}";
    }

    private sealed record MaxioResponse(HttpStatusCode StatusCode, string Body, TimeSpan? RetryAfter);
}

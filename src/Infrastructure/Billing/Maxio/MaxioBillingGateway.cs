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
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// <see cref="ISubscriptionBillingGateway"/> backed by the Maxio Advanced Billing REST API.
/// </summary>
/// <remarks>
/// Authenticates with HTTP Basic (API key as the user name, "x" as the password) over TLS, talks JSON,
/// keeps within Maxio's concurrency limit through <see cref="MaxioRequestGate"/>, retries only safe (GET)
/// calls, and translates every failure into a <see cref="BillingException"/> that never carries credentials.
/// </remarks>
public class MaxioBillingGateway : ISubscriptionBillingGateway
{
    public const string HttpClientName = "Maxio";

    private const int PageSize = 200; // the maximum Maxio allows
    private const int MaxPages = 50;
    private const int MaxGetAttempts = 3;

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        // Maxio does not promise that ids stay JSON numbers.
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly IOptionsMonitor<MaxioOptions> _options;
    private readonly MaxioRequestGate _gate;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient httpClient,
        IOptionsMonitor<MaxioOptions> options,
        MaxioRequestGate gate,
        IMemoryCache cache,
        ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _options = options;
        _gate = gate;
        _cache = cache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var options = GetOptions();
        var family = options.ProductFamilyHandle!.Trim();
        var cacheKey = $"maxio:plans:{options.GetBaseAddress()}:{family}";

        if (options.PlanCacheSeconds > 0 && _cache.TryGetValue(cacheKey, out IReadOnlyList<SubscriptionPlan>? cached) && cached is not null)
        {
            return cached;
        }

        var plans = new List<SubscriptionPlan>();
        for (var page = 1; page <= MaxPages; page++)
        {
            // GET /product_families/{product_family_id}/products.json - the id may be "handle:{api handle}".
            var response = await SendAsync(options, HttpMethod.Get,
                $"product_families/handle:{Uri.EscapeDataString(family)}/products.json?page={page}&per_page={PageSize}",
                body: null, cancellationToken);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                _logger.LogError("Maxio product family '{ProductFamilyHandle}' does not exist on the configured site.", family);
                throw new BillingException(BillingErrorKind.NotConfigured,
                    $"Subscription billing is misconfigured: product family '{family}' was not found.");
            }

            var products = Deserialize<List<MaxioProductEnvelope>>(response) ?? new List<MaxioProductEnvelope>();
            plans.AddRange(products
                .Select(e => e.Product)
                .Where(p => p is not null && p.ArchivedAt is null && !string.IsNullOrWhiteSpace(p.Handle))
                .Select(p => ToPlan(p!)));

            if (products.Count < PageSize)
            {
                break;
            }
        }

        IReadOnlyList<SubscriptionPlan> result = plans;
        if (options.PlanCacheSeconds > 0)
        {
            _cache.Set(cacheKey, result, TimeSpan.FromSeconds(options.PlanCacheSeconds));
        }

        return result;
    }

    public async Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var options = GetOptions();

        // GET /customers/lookup.json?reference= - 404 when no customer carries the reference.
        var response = await SendAsync(options, HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", body: null, cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        return ToCustomer(Deserialize<MaxioCustomerEnvelope>(response)?.Customer);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default)
    {
        var options = GetOptions();

        // POST /customers.json - Maxio allows only one customer per reference value.
        var response = await SendAsync(options, HttpMethod.Post, "customers.json",
            new MaxioCreateCustomerRequest
            {
                Customer = new MaxioCreateCustomer
                {
                    FirstName = customer.FirstName,
                    LastName = customer.LastName,
                    Email = customer.Email,
                    Reference = customer.Reference
                }
            }, cancellationToken);

        EnsureFound(response);
        return ToCustomer(Deserialize<MaxioCustomerEnvelope>(response)?.Customer);
    }

    public async Task<IReadOnlyList<PlanSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var options = GetOptions();
        var family = options.ProductFamilyHandle!.Trim();

        // GET /customers/{customer_id}/subscriptions.json
        var response = await SendAsync(options, HttpMethod.Get, $"customers/{customerId}/subscriptions.json", body: null, cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return Array.Empty<PlanSubscription>();
        }

        var subscriptions = Deserialize<List<MaxioSubscriptionEnvelope>>(response) ?? new List<MaxioSubscriptionEnvelope>();
        return subscriptions
            .Select(e => e.Subscription)
            .Where(s => s is not null && string.Equals(s.Product?.ProductFamily?.Handle, family, StringComparison.OrdinalIgnoreCase))
            .Select(s => ToSubscription(s!, customerId))
            .ToList();
    }

    public async Task<PlanSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string uniquenessToken,
        CancellationToken cancellationToken = default)
    {
        var options = GetOptions();

        // POST /subscriptions.json
        var response = await SendAsync(options, HttpMethod.Post, "subscriptions.json",
            new MaxioCreateSubscriptionRequest
            {
                Subscription = new MaxioCreateSubscription
                {
                    ProductHandle = planHandle,
                    CustomerId = customerId,
                    PaymentCollectionMethod = string.IsNullOrWhiteSpace(options.PaymentCollectionMethod)
                        ? null
                        : options.PaymentCollectionMethod.Trim()
                },
                UniquenessToken = uniquenessToken
            }, cancellationToken);

        EnsureFound(response);
        var subscription = Deserialize<MaxioSubscriptionEnvelope>(response)?.Subscription
            ?? throw UnexpectedResponse(response, "the response did not contain a subscription");

        return ToSubscription(subscription, customerId);
    }

    private MaxioOptions GetOptions()
    {
        var options = _options.CurrentValue;
        var problems = options.GetConfigurationProblems();
        if (problems.Count > 0)
        {
            _logger.LogError("Maxio subscription billing is not configured: {Problems}.", string.Join("; ", problems));
            throw new BillingException(BillingErrorKind.NotConfigured,
                $"Subscription billing is not configured ({string.Join("; ", problems)}).");
        }

        return options;
    }

    /// <summary>
    /// Sends a call and returns the response when it is 2xx or 404; every other outcome throws. GETs are
    /// retried on transient failures. POSTs are not: whether a failed POST took effect has to be decided by
    /// the caller, by reading state back.
    /// </summary>
    private async Task<MaxioResponse> SendAsync(MaxioOptions options, HttpMethod method, string relativeUrl, object? body, CancellationToken cancellationToken)
    {
        var maxAttempts = method == HttpMethod.Get ? MaxGetAttempts : 1;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await SendOnceAsync(options, method, relativeUrl, body, cancellationToken);
            }
            catch (BillingException ex) when (ex.Kind == BillingErrorKind.Unavailable && attempt < maxAttempts)
            {
                var backoff = TimeSpan.FromMilliseconds((200 * Math.Pow(3, attempt - 1)) + Random.Shared.Next(0, 100));
                _logger.LogWarning("Maxio {Method} {Path} failed (attempt {Attempt} of {MaxAttempts}): {Reason} Retrying in {Backoff} ms.",
                    method, PathOf(relativeUrl), attempt, maxAttempts, ex.Message, (int)backoff.TotalMilliseconds);
                await Task.Delay(backoff, cancellationToken);
            }
        }
    }

    private async Task<MaxioResponse> SendOnceAsync(MaxioOptions options, HttpMethod method, string relativeUrl, object? body, CancellationToken cancellationToken)
    {
        // The query string can carry a customer reference; log the path only.
        var path = PathOf(relativeUrl);

        using var slot = await _gate.EnterAsync(cancellationToken);
        using var request = new HttpRequestMessage(method, $"{options.GetBaseAddress()}/{relativeUrl}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey!.Trim()}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body, body.GetType(), _jsonOptions), Encoding.UTF8, "application/json");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.TimeoutSeconds, 1, 120)));

        var stopwatch = Stopwatch.StartNew();
        HttpStatusCode statusCode;
        string content;
        TimeSpan? retryAfter;
        try
        {
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token);
            statusCode = response.StatusCode;
            retryAfter = response.Headers.RetryAfter?.Delta
                ?? (response.Headers.RetryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : null);
            content = await response.Content.ReadAsStringAsync(timeout.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio {Method} {Path} timed out after {Elapsed} ms.", method, path, stopwatch.ElapsedMilliseconds);
            throw new BillingException(BillingErrorKind.Timeout, "The billing provider did not respond in time.", innerException: ex);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning("Maxio {Method} {Path} failed after {Elapsed} ms: {Error}", method, path, stopwatch.ElapsedMilliseconds, ex.Message);
            throw new BillingException(BillingErrorKind.Unavailable, "The billing provider could not be reached.", innerException: ex);
        }

        _logger.LogInformation("Maxio {Method} {Path} responded {StatusCode} in {Elapsed} ms.", method, path, (int)statusCode, stopwatch.ElapsedMilliseconds);

        var result = new MaxioResponse(statusCode, content, method, path);
        if (((int)statusCode >= 200 && (int)statusCode < 300) || statusCode == HttpStatusCode.NotFound)
        {
            return result;
        }

        var errors = ReadErrors(content);
        switch (statusCode)
        {
            case HttpStatusCode.Unauthorized:
            case HttpStatusCode.Forbidden:
                _logger.LogError("Maxio rejected the configured credentials ({StatusCode}) for {Method} {Path}.", (int)statusCode, method, path);
                throw new BillingException(BillingErrorKind.NotConfigured, "Subscription billing is misconfigured: the billing provider rejected our credentials.");

            case HttpStatusCode.Conflict:
                throw new BillingException(BillingErrorKind.DuplicateSubmission, "The billing provider has already received this submission.", errors);

            case HttpStatusCode.UnprocessableEntity:
                _logger.LogWarning("Maxio refused {Method} {Path}: {Errors}", method, path, string.Join(" | ", errors));
                throw new BillingException(BillingErrorKind.Rejected,
                    errors.Count > 0
                        ? $"The billing provider refused the request: {string.Join(" ", errors)}"
                        : "The billing provider refused the request.",
                    errors);

            case HttpStatusCode.TooManyRequests:
                // Maxio asks clients to stop and wait rather than retry; hold back every call for a while.
                var cooldown = retryAfter is { } wait && wait > TimeSpan.Zero
                    ? wait
                    : TimeSpan.FromSeconds(Math.Max(1, options.RateLimitCooldownSeconds));
                _gate.Pause(cooldown);
                _logger.LogWarning("Maxio throttled {Method} {Path}; pausing calls for {Cooldown} s.", method, path, (int)cooldown.TotalSeconds);
                throw new BillingException(BillingErrorKind.RateLimited, "The billing provider is limiting requests. Please try again later.", retryAfter: cooldown);

            default:
                throw UnexpectedResponse(result, $"status {(int)statusCode}");
        }
    }

    private void EnsureFound(MaxioResponse response)
    {
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw UnexpectedResponse(response, "status 404");
        }
    }

    private BillingException UnexpectedResponse(MaxioResponse response, string reason)
    {
        _logger.LogWarning("Maxio {Method} {Path} returned an unexpected response: {Reason}.", response.Method, response.Path, reason);
        return new BillingException(BillingErrorKind.Unavailable, "The billing provider returned an unexpected response.");
    }

    private T? Deserialize<T>(MaxioResponse response)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(response.Content, _jsonOptions);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning("Maxio {Method} {Path} returned a body that could not be read: {Error}", response.Method, response.Path, ex.Message);
            throw new BillingException(BillingErrorKind.Unavailable, "The billing provider returned an unexpected response.", innerException: ex);
        }
    }

    /// <summary>Reads Maxio's error body: <c>{"errors": ["..."]}</c>, or occasionally <c>{"errors": {"field": "..."}}</c>.</summary>
    private static IReadOnlyList<string> ReadErrors(string content)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(content))
        {
            return errors;
        }

        try
        {
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("errors", out var element))
            {
                return errors;
            }

            switch (element.ValueKind)
            {
                case JsonValueKind.Array:
                    errors.AddRange(element.EnumerateArray().Select(Describe));
                    break;
                case JsonValueKind.Object:
                    errors.AddRange(element.EnumerateObject().Select(p => $"{p.Name}: {Describe(p.Value)}"));
                    break;
                case JsonValueKind.String:
                    errors.Add(element.GetString()!);
                    break;
            }
        }
        catch (JsonException)
        {
            // Not JSON (e.g. a plain-text or HTML error page): there is nothing useful to relay.
        }

        return errors.Where(e => !string.IsNullOrWhiteSpace(e)).ToList();

        static string Describe(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
    }

    private BillingCustomer ToCustomer(MaxioCustomer? customer)
    {
        if (customer is null || customer.Id <= 0)
        {
            _logger.LogWarning("Maxio returned a customer response without a customer.");
            throw new BillingException(BillingErrorKind.Unavailable, "The billing provider returned an unexpected response.");
        }

        return new BillingCustomer { Id = customer.Id, Reference = customer.Reference, Email = customer.Email };
    }

    private static SubscriptionPlan ToPlan(MaxioProduct product) => new()
    {
        Id = product.Id,
        Handle = product.Handle!,
        Name = string.IsNullOrWhiteSpace(product.Name) ? product.Handle! : product.Name,
        Description = string.IsNullOrWhiteSpace(product.Description) ? null : product.Description,
        PriceInCents = product.PriceInCents ?? 0,
        Interval = product.Interval ?? 1,
        IntervalUnit = product.IntervalUnit ?? "month",
        InitialChargeInCents = product.InitialChargeInCents is > 0 ? product.InitialChargeInCents : null,
        // Maxio reports a trial interval unit even for products without a trial; the interval is what counts.
        TrialInterval = product.TrialInterval is > 0 ? product.TrialInterval : null,
        TrialIntervalUnit = product.TrialInterval is > 0 ? product.TrialIntervalUnit : null,
        TrialPriceInCents = product.TrialInterval is > 0 ? product.TrialPriceInCents ?? 0 : null,
        RequiresPaymentMethod = product.RequireCreditCard ?? false
    };

    private static PlanSubscription ToSubscription(MaxioSubscription subscription, long customerId) => new()
    {
        Id = subscription.Id,
        State = subscription.State ?? "unknown",
        CustomerId = subscription.Customer?.Id is > 0 ? subscription.Customer.Id : customerId,
        PlanId = subscription.Product?.Id,
        PlanHandle = subscription.Product?.Handle,
        PlanName = subscription.Product?.Name,
        ProductFamilyHandle = subscription.Product?.ProductFamily?.Handle,
        PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0,
        Currency = subscription.Currency,
        Interval = subscription.Product?.Interval,
        IntervalUnit = subscription.Product?.IntervalUnit,
        // next_assessment_at is when Maxio will next try to collect; it normally equals the period end.
        NextBillingAt = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
        CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        ActivatedAt = subscription.ActivatedAt,
        CreatedAt = subscription.CreatedAt,
        CanceledAt = subscription.CanceledAt,
        PaymentCollectionMethod = subscription.PaymentCollectionMethod
    };

    private static string PathOf(string relativeUrl)
    {
        var query = relativeUrl.IndexOf('?');
        return "/" + (query >= 0 ? relativeUrl[..query] : relativeUrl);
    }

    private sealed record MaxioResponse(HttpStatusCode StatusCode, string Content, HttpMethod Method, string Path);
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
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
/// <see cref="IBillingGateway"/> backed by the Maxio Advanced Billing REST API.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PageSize = 200; // the maximum Maxio allows
    private const int MaxReadAttempts = 3;
    private const int MaxLoggedBodyLength = 500;

    private static readonly TimeSpan _siteCacheDuration = TimeSpan.FromMinutes(10);

    // Maxio asks callers to pause for "a few minutes" after a 429.
    private static readonly TimeSpan _defaultRateLimitPause = TimeSpan.FromMinutes(2);

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly IOptionsMonitor<MaxioOptions> _optionsMonitor;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient httpClient,
        IOptionsMonitor<MaxioOptions> optionsMonitor,
        IMemoryCache cache,
        ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _optionsMonitor = optionsMonitor;
        _cache = cache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var family = GetOptions().ProductFamilyHandle!;
        var products = new List<MaxioProduct>();

        for (var page = 1; ; page++)
        {
            var batch = await GetAsync<List<MaxioProductEnvelope>>(
                $"product_families/handle:{Uri.EscapeDataString(family)}/products.json?page={page}&per_page={PageSize}",
                cancellationToken);

            if (batch is null)
            {
                _logger.LogError("Maxio product family '{ProductFamilyHandle}' does not exist on the configured site.", family);
                throw new BillingConfigurationException();
            }

            products.AddRange(batch.Select(e => e.Product).OfType<MaxioProduct>());
            if (batch.Count < PageSize)
            {
                break;
            }
        }

        var site = await GetSiteAsync(cancellationToken);

        // Plans are addressed by handle, so a product without one cannot be offered.
        return products
            .Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
            .Select(p => new SubscriptionPlan(
                p.Handle!,
                p.Name ?? p.Handle!,
                p.Description,
                p.PriceInCents,
                site?.Currency,
                p.Interval,
                p.IntervalUnit ?? string.Empty,
                p.RequireCreditCard ?? false))
            .OrderBy(p => p.PriceInCents)
            .ThenBy(p => p.Handle, StringComparer.Ordinal)
            .ToList();
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        var envelope = await GetAsync<MaxioCustomerEnvelope>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

        return envelope is null ? null : new BillingCustomer(Require(envelope.Customer).Id, reference);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default)
    {
        var request = new MaxioCreateCustomerRequest(
            new MaxioNewCustomer(customer.FirstName, customer.LastName, customer.Email, customer.Reference),
            NewUniquenessToken());

        var envelope = await PostAsync<MaxioCustomerEnvelope>("customers.json", request, cancellationToken);
        return new BillingCustomer(Require(envelope.Customer).Id, customer.Reference);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var envelopes = await GetAsync<List<MaxioSubscriptionEnvelope>>($"customers/{customerId}/subscriptions.json", cancellationToken);

        return envelopes?.Select(e => e.Subscription).OfType<MaxioSubscription>().Select(ToSubscription).ToList()
            ?? new List<CustomerSubscription>();
    }

    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default)
    {
        var envelope = await GetAsync<MaxioSubscriptionEnvelope>(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

        return envelope is null ? null : ToSubscription(Require(envelope.Subscription));
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference, CancellationToken cancellationToken = default)
    {
        // With "automatic" collection Maxio refuses a paid signup that has no payment method on file, so
        // subscriptions are invoiced instead. The name of that method depends on the site's invoicing architecture.
        var site = await GetSiteAsync(cancellationToken);
        var collectionMethod = site?.RelationshipInvoicingEnabled == false ? "invoice" : "remittance";

        var request = new MaxioCreateSubscriptionRequest(
            new MaxioNewSubscription(customerId, planHandle, reference, collectionMethod),
            NewUniquenessToken());

        var envelope = await PostAsync<MaxioSubscriptionEnvelope>("subscriptions.json", request, cancellationToken);
        return ToSubscription(Require(envelope.Subscription));
    }

    /// <summary>
    /// Site-wide facts that change rarely. They only refine other calls, so failing to read them is not fatal.
    /// </summary>
    private async Task<MaxioSite?> GetSiteAsync(CancellationToken cancellationToken)
    {
        var cacheKey = (typeof(MaxioSite), GetOptions().GetApiBaseAddress());
        if (_cache.TryGetValue(cacheKey, out MaxioSite? site))
        {
            return site;
        }

        try
        {
            site = (await GetAsync<MaxioSiteEnvelope>("site.json", cancellationToken))?.Site;
        }
        catch (BillingException ex)
        {
            _logger.LogWarning(ex, "Could not read the Maxio site settings; continuing without them.");
            return null;
        }

        if (site is not null)
        {
            _cache.Set(cacheKey, site, _siteCacheDuration);
        }

        return site;
    }

    private static CustomerSubscription ToSubscription(MaxioSubscription subscription)
    {
        var result = new CustomerSubscription(
            subscription.Id,
            subscription.Reference,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0,
            subscription.Currency,
            subscription.Product?.Interval,
            subscription.Product?.IntervalUnit,
            subscription.State ?? "unknown",
            (subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt)?.ToUniversalTime(),
            subscription.CancelAtEndOfPeriod ?? false,
            subscription.CreatedAt?.ToUniversalTime());

        return result.HasEnded || result.CancelAtEndOfPeriod ? result with { NextBillingAt = null } : result;
    }

    /// <summary>Reads a resource, retrying transient failures. Returns null when it does not exist.</summary>
    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        for (var attempt = 1; ; attempt++)
        {
            using var request = CreateRequest(HttpMethod.Get, path);
            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(request, cancellationToken);
            }
            catch (HttpRequestException ex) when (attempt < MaxReadAttempts)
            {
                _logger.LogWarning(ex, "Maxio GET failed (attempt {Attempt}); retrying.", attempt);
                await DelayBeforeRetryAsync(attempt, cancellationToken);
                continue;
            }
            catch (Exception ex) when (IsTransportFailure(ex, cancellationToken))
            {
                _logger.LogError(ex, "Maxio GET failed.");
                throw new BillingUnavailableException(ex);
            }

            using (response)
            {
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }

                if ((int)response.StatusCode >= 500 && attempt < MaxReadAttempts)
                {
                    _logger.LogWarning("Maxio GET returned {StatusCode} (attempt {Attempt}); retrying.", (int)response.StatusCode, attempt);
                    await DelayBeforeRetryAsync(attempt, cancellationToken);
                    continue;
                }

                return await ReadAsync<T>(response, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Sends a write exactly once. After an ambiguous failure the caller settles the outcome by looking
    /// the reference up, which is conclusive where a blind retry would not be.
    /// </summary>
    private async Task<T> PostAsync<T>(string path, object body, CancellationToken cancellationToken) where T : class
    {
        using var request = CreateRequest(HttpMethod.Post, path);
        request.Content = JsonContent.Create(body, body.GetType(), options: _json);
        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            return await ReadAsync<T>(response, cancellationToken);
        }
        catch (Exception ex) when (IsTransportFailure(ex, cancellationToken))
        {
            _logger.LogError(ex, "Maxio POST {Path} failed; its outcome is unknown.", path);
            throw new BillingUnavailableException(ex);
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string path)
    {
        var options = GetOptions();
        var request = new HttpRequestMessage(method, $"{options.GetApiBaseAddress()}/{path}");

        // Basic authentication: the API key is the user name and the password is a literal "X".
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey}:X")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    private async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken) where T : class
    {
        if (!response.IsSuccessStatusCode)
        {
            throw await ToExceptionAsync(response, cancellationToken);
        }

        try
        {
            return Require(await response.Content.ReadFromJsonAsync<T>(_json, cancellationToken));
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Maxio returned a response that could not be understood.");
            throw new BillingUnavailableException(ex);
        }
    }

    private async Task<BillingException> ToExceptionAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var method = response.RequestMessage?.Method;
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        _logger.LogWarning("Maxio {Method} {Path} returned {StatusCode}: {Body}",
            method,
            response.RequestMessage?.RequestUri?.AbsolutePath,
            (int)response.StatusCode,
            body.Length > MaxLoggedBodyLength ? body[..MaxLoggedBodyLength] : body);

        return response.StatusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new BillingConfigurationException(),
            HttpStatusCode.TooManyRequests => new BillingUnavailableException(
                retryAfter: response.Headers.RetryAfter?.Delta ?? _defaultRateLimitPause),
            // 409 is Maxio's duplicate-submission response. A refused read is never the shopper's doing.
            HttpStatusCode.BadRequest or HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity
                when method != HttpMethod.Get => new BillingRejectedException(),
            _ => new BillingUnavailableException()
        };
    }

    private MaxioOptions GetOptions()
    {
        try
        {
            return _optionsMonitor.CurrentValue;
        }
        catch (OptionsValidationException ex)
        {
            _logger.LogError("Maxio is not configured correctly: {Failures}", ex.Message);
            throw new BillingConfigurationException(ex);
        }
    }

    private static T Require<T>(T? value) where T : class
        => value ?? throw new BillingUnavailableException(new JsonException($"Maxio response lacked the expected {typeof(T).Name}."));

    private static bool IsTransportFailure(Exception exception, CancellationToken cancellationToken)
        => exception is HttpRequestException or System.IO.IOException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    private static Task DelayBeforeRetryAsync(int attempt, CancellationToken cancellationToken)
        => Task.Delay(TimeSpan.FromMilliseconds(200 * attempt + Random.Shared.Next(100)), cancellationToken);

    private static string NewUniquenessToken() => Guid.NewGuid().ToString();
}

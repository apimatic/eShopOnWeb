using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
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

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Talks to the Maxio Advanced Billing API.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PageSize = 200;
    private const string CurrencyCacheKey = "Maxio:SiteCurrency";

    private static readonly TimeSpan _currencyCacheDuration = TimeSpan.FromHours(1);
    private static readonly TimeSpan[] _readRetryDelays = { TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1) };

    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioSettings _settings;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient httpClient, IOptions<MaxioSettings> settings, IMemoryCache cache, ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _cache = cache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        EnsureConfigured();

        var getProducts = ListProductsAsync(cancellationToken);
        var getCurrency = GetSiteCurrencyAsync(cancellationToken);
        await Task.WhenAll(getProducts, getCurrency);

        var currency = await getCurrency;
        return (await getProducts)
            .Where(p => !string.IsNullOrEmpty(p.Handle) && p.ArchivedAt is null)
            .Select(p => new SubscriptionPlan(
                p.Handle!,
                p.Name ?? p.Handle!,
                p.Description,
                ToAmount(p.PriceInCents),
                currency,
                p.Interval,
                p.IntervalUnit ?? "month",
                p.RequireCreditCard ?? false))
            .OrderBy(p => p.Price)
            .ToList();
    }

    public async Task<long?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var envelope = await GetAsync<CustomerEnvelope>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return envelope is null ? null : Require(envelope.Customer).Id;
    }

    public async Task<long> CreateCustomerAsync(string reference, Subscriber subscriber, CancellationToken cancellationToken)
    {
        // Maxio insists on a first and last name, neither of which eShopOnWeb asks its users for.
        var firstName = subscriber.Email.Split('@')[0];
        var request = new CreateCustomerRequest(new NewCustomer(firstName, "Customer", subscriber.Email, reference));

        var envelope = await PostAsync<CreateCustomerRequest, CustomerEnvelope>("customers.json", request, cancellationToken);
        return envelope.Customer?.Id ?? throw new BillingOutcomeUnknownException();
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        // A customer that disappeared since it was looked up has no subscriptions.
        var envelopes = await GetAsync<List<SubscriptionEnvelope>>($"customers/{customerId}/subscriptions.json", cancellationToken);
        return envelopes?.Select(e => ToSubscription(Require(e.Subscription))).ToList() ?? new List<CustomerSubscription>();
    }

    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var envelope = await GetAsync<SubscriptionEnvelope>($"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return envelope is null ? null : ToSubscription(Require(envelope.Subscription));
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(string reference, long customerId, string planHandle, CancellationToken cancellationToken)
    {
        // Customers are invoiced ("remittance") because no payment method is collected from them. With automatic
        // collection, Maxio refuses to sign up a customer without a payment method if there is anything to pay,
        // even for products that do not require one.
        //
        // Maxio's "uniqueness_token" is not used: it stays burned for an hour even if the request it was sent with
        // failed. The unique reference offers the same protection without locking the customer out.
        var request = new CreateSubscriptionRequest(new NewSubscription(planHandle, customerId, reference, "remittance"));

        var envelope = await PostAsync<CreateSubscriptionRequest, SubscriptionEnvelope>("subscriptions.json", request, cancellationToken);
        return envelope.Subscription is { } subscription ? ToSubscription(subscription) : throw new BillingOutcomeUnknownException();
    }

    private async Task<List<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken)
    {
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var family = Uri.EscapeDataString(_settings.ProductFamilyHandle!.Trim());
            var envelopes = await GetAsync<List<ProductEnvelope>>(
                $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}", cancellationToken);

            if (envelopes is null)
            {
                _logger.LogError("Maxio has no product family with the handle configured in Maxio:ProductFamilyHandle");
                throw new BillingUnavailableException();
            }

            products.AddRange(envelopes.Select(e => Require(e.Product)));
            if (envelopes.Count < PageSize)
            {
                return products;
            }
        }
    }

    /// <summary>
    /// Products are priced in the site's currency, which is not part of the product itself. Not knowing it is no
    /// reason to withhold the plans.
    /// </summary>
    private async Task<string?> GetSiteCurrencyAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(CurrencyCacheKey, out string? currency))
        {
            return currency;
        }

        try
        {
            currency = (await GetAsync<SiteEnvelope>("site.json", cancellationToken))?.Site?.Currency;
        }
        catch (BillingException ex)
        {
            _logger.LogWarning(ex, "Could not determine the currency of the Maxio site");
        }

        if (currency is not null)
        {
            _cache.Set(CurrencyCacheKey, currency, _currencyCacheDuration);
        }
        return currency;
    }

    /// <returns>The response, or null if Maxio responds that the resource does not exist.</returns>
    private async Task<T?> GetAsync<T>(string uri, CancellationToken cancellationToken) where T : class
    {
        EnsureConfigured();

        for (var attempt = 0; ; attempt++)
        {
            var canRetry = attempt < _readRetryDelays.Length;
            try
            {
                using var response = await _httpClient.GetAsync(uri, cancellationToken);
                if (response.IsSuccessStatusCode)
                {
                    return await ReadAsync<T>(response, cancellationToken);
                }

                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }

                if (!canRetry || !IsServerError(response))
                {
                    await LogFailureAsync(response, cancellationToken);
                    throw new BillingUnavailableException();
                }
            }
            catch (HttpRequestException ex)
            {
                if (!canRetry)
                {
                    _logger.LogError(ex, "Maxio could not be reached");
                    throw new BillingUnavailableException(ex);
                }
            }
            catch (JsonException ex)
            {
                _logger.LogError(ex, "Maxio sent an unintelligible response to GET {Path}", PathOf(uri));
                throw new BillingUnavailableException(ex);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "Maxio did not respond in time to GET {Path}", PathOf(uri));
                throw new BillingUnavailableException(ex);
            }

            await Task.Delay(_readRetryDelays[attempt], cancellationToken);
        }
    }

    /// <summary>
    /// Creates a record. Never retried here, because it could already have been created.
    /// </summary>
    private async Task<TResponse> PostAsync<TRequest, TResponse>(string uri, TRequest request, CancellationToken cancellationToken) where TResponse : class
    {
        EnsureConfigured();

        try
        {
            using var response = await _httpClient.PostAsJsonAsync(uri, request, _jsonOptions, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return await ReadAsync<TResponse>(response, cancellationToken);
            }

            var errors = await LogFailureAsync(response, cancellationToken);
            throw response.StatusCode switch
            {
                HttpStatusCode.Conflict => new BillingReferenceConflictException(errors),
                HttpStatusCode.UnprocessableEntity when errors.Any(IsReferenceTaken) => new BillingReferenceConflictException(errors),
                HttpStatusCode.UnprocessableEntity or HttpStatusCode.BadRequest => new BillingRequestRejectedException(errors),
                _ when IsServerError(response) => new BillingOutcomeUnknownException(),
                _ => new BillingUnavailableException()
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogError(ex, "Maxio gave no conclusive response to POST {Path}", PathOf(uri));
            throw new BillingOutcomeUnknownException(ex);
        }
    }

    private void EnsureConfigured()
    {
        var invalidSettings = _settings.GetInvalidSettings();
        if (invalidSettings.Count > 0)
        {
            _logger.LogError("Maxio cannot be used because of missing or invalid settings: {Settings}", string.Join(", ", invalidSettings));
            throw new BillingUnavailableException();
        }
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken) where T : class
        => await response.Content.ReadFromJsonAsync<T>(_jsonOptions, cancellationToken) ?? throw new JsonException("The response is empty.");

    private async Task<IReadOnlyList<string>> LogFailureAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var errors = ParseErrors(await response.Content.ReadAsStringAsync(cancellationToken));
        var level = (int)response.StatusCode is 409 or 422 ? LogLevel.Warning : LogLevel.Error;

        // The query string is left out because it can contain the user's email address.
        _logger.Log(level, "Maxio responded with {StatusCode} to {Method} {Path}: {Errors}", (int)response.StatusCode,
            response.RequestMessage?.Method, response.RequestMessage?.RequestUri?.AbsolutePath, string.Join(" ", errors));
        return errors;
    }

    /// <summary>
    /// Maxio reports errors as <c>{"errors": ["..."]}</c> or <c>{"errors": {"field": "..."}}</c>, but not
    /// all failures come with a JSON body.
    /// </summary>
    private static IReadOnlyList<string> ParseErrors(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("errors", out var errors))
            {
                return errors.ValueKind switch
                {
                    JsonValueKind.Array => errors.EnumerateArray().Select(e => e.ToString()).ToList(),
                    JsonValueKind.Object => errors.EnumerateObject().Select(e => $"{e.Name}: {e.Value}").ToList(),
                    _ => new[] { errors.ToString() }
                };
            }
        }
        catch (JsonException)
        {
            // Fall through to an empty list; the status code says enough.
        }
        return Array.Empty<string>();
    }

    // "Reference: must be unique - that value has been taken."
    private static bool IsReferenceTaken(string error)
        => error.StartsWith("reference", StringComparison.OrdinalIgnoreCase)
        && (error.Contains("taken", StringComparison.OrdinalIgnoreCase) || error.Contains("unique", StringComparison.OrdinalIgnoreCase));

    private static bool IsServerError(HttpResponseMessage response) => (int)response.StatusCode >= 500;

    private static string PathOf(string uri) => uri.Split('?')[0];

    private static decimal ToAmount(long cents) => cents / 100m;

    private static T Require<T>(T? value) where T : class => value ?? throw new BillingUnavailableException();

    private static CustomerSubscription ToSubscription(MaxioSubscription subscription) => new(
        subscription.Id,
        subscription.Product?.Handle,
        subscription.Product?.Name,
        ToAmount(subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0),
        subscription.Currency,
        subscription.Product?.Interval,
        subscription.Product?.IntervalUnit,
        subscription.State ?? "unknown",
        subscription.NextAssessmentAt?.ToUniversalTime(),
        subscription.CreatedAt?.ToUniversalTime(),
        subscription.CancelAtEndOfPeriod ?? false);
}

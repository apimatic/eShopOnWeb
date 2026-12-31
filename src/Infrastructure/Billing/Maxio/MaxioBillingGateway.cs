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
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>Remembers the site currency, which product listings do not include.</summary>
public sealed class MaxioSiteCache
{
    public string? Currency { get; set; }
}

public class MaxioBillingGateway : IBillingGateway
{
    /// <summary>
    /// Shoppers are not asked for a card, and Maxio refuses "automatic" collection without one.
    /// With "remittance" the subscription is invoiced instead.
    /// </summary>
    private const string PaymentCollectionMethod = "remittance";

    private const int PageSize = 200;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _http;
    private readonly MaxioOptions _options;
    private readonly MaxioSiteCache _siteCache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient http, MaxioOptions options, MaxioSiteCache siteCache,
        ILogger<MaxioBillingGateway> logger)
    {
        _http = http;
        _options = options;
        _siteCache = siteCache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var currency = await GetSiteCurrencyAsync(cancellationToken);
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle!);
        var products = new List<MaxioProduct>();

        for (var page = 1; ; page++)
        {
            var batch = await GetAsync<List<MaxioProductResponse>>(
                $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}", cancellationToken);
            if (batch is null)
            {
                _logger.LogError("Maxio has no product family with the handle set in {Setting}",
                    $"{MaxioOptions.SectionName}:{nameof(MaxioOptions.ProductFamilyHandle)}");
                throw new BillingUnavailableException("Subscription plans are not available.");
            }

            products.AddRange(batch.Select(r => r.Product).OfType<MaxioProduct>());
            if (batch.Count < PageSize) break;
        }

        return products
            .Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
            .OrderBy(p => p.PriceInCents).ThenBy(p => p.Handle, StringComparer.Ordinal)
            .Select(p => new SubscriptionPlan(p.Handle!, p.Name ?? p.Handle!, p.Description, p.PriceInCents,
                currency, p.Interval, p.IntervalUnit ?? "month", p.TrialInterval, p.TrialIntervalUnit,
                p.InitialChargeInCents, p.RequireCreditCard))
            .ToList();
    }

    public async Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var result = await GetAsync<MaxioCustomerResponse>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return result is null ? null : ToCustomer(result);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var body = new MaxioCreateCustomerRequest(new MaxioCustomerAttributes(
            customer.FirstName, customer.LastName, customer.Email, customer.Reference));

        var result = await PostAsync<MaxioCustomerResponse>("customers.json", body, customer.Reference, cancellationToken);
        return ToCustomer(result);
    }

    public async Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var result = await GetAsync<List<MaxioSubscriptionResponse>>(
            $"customers/{customerId}/subscriptions.json", cancellationToken)
            ?? throw new BillingUnavailableException();

        return result.Select(r => r.Subscription).OfType<MaxioSubscription>().Select(ToSubscription).ToList();
    }

    public async Task<BillingSubscription?> FindSubscriptionByReferenceAsync(string reference,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var result = await GetAsync<MaxioSubscriptionResponse>(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return result?.Subscription is null ? null : ToSubscription(result.Subscription);
    }

    public async Task<BillingSubscription> CreateSubscriptionAsync(long customerId, string planHandle,
        string reference, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var body = new MaxioCreateSubscriptionRequest(new MaxioSubscriptionAttributes(
            planHandle, customerId, reference, PaymentCollectionMethod));

        var result = await PostAsync<MaxioSubscriptionResponse>("subscriptions.json", body, reference, cancellationToken);
        return result.Subscription is null
            ? throw new BillingUnavailableException()
            : ToSubscription(result.Subscription);
    }

    private async Task<string?> GetSiteCurrencyAsync(CancellationToken cancellationToken)
    {
        if (_siteCache.Currency is null)
        {
            try
            {
                var result = await GetAsync<MaxioSiteResponse>("site.json", cancellationToken);
                _siteCache.Currency = result?.Site?.Currency;
            }
            catch (BillingException ex)
            {
                // Plans are still worth listing without it.
                _logger.LogWarning("Could not read the Maxio site currency: {Error}", ex.Message);
            }
        }

        return _siteCache.Currency;
    }

    private void EnsureConfigured()
    {
        if (!_options.IsConfigured)
        {
            throw new BillingNotConfiguredException();
        }
    }

    /// <summary>Returns null when Maxio answers 404.</summary>
    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound) return null;

        await EnsureSuccessAsync(response, reference: null, cancellationToken);
        return await ReadAsync<T>(response, cancellationToken);
    }

    private async Task<T> PostAsync<T>(string path, object body, string reference, CancellationToken cancellationToken)
        where T : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(body, body.GetType(), options: Json)
        };
        using var response = await SendAsync(request, cancellationToken);

        await EnsureSuccessAsync(response, reference, cancellationToken);
        return await ReadAsync<T>(response, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return await _http.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError("Could not reach Maxio: {Error}", ex.Message);
            throw new BillingUnavailableException(innerException: ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError("Maxio did not answer in time");
            throw new BillingUnavailableException(innerException: ex);
        }
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage response, string? reference,
        CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode) return;

        var status = response.StatusCode;
        if (status == HttpStatusCode.UnprocessableEntity)
        {
            var errors = ParseErrors(await response.Content.ReadAsStringAsync(cancellationToken));
            if (reference is not null && errors.Any(IsReferenceTaken))
            {
                throw new DuplicateBillingReferenceException(reference);
            }

            _logger.LogWarning("Maxio rejected a request: {Errors}", string.Join(" ", errors));
            throw new BillingRejectedException(errors);
        }

        if (status == HttpStatusCode.Conflict)
        {
            throw new BillingConflictException();
        }

        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            _logger.LogError("Maxio refused the credentials ({StatusCode}); check the {Section} settings",
                (int)status, MaxioOptions.SectionName);
        }
        else
        {
            _logger.LogError("Maxio request failed with status {StatusCode}", (int)status);
        }

        throw new BillingUnavailableException(retryAfter: response.Headers.RetryAfter?.Delta);
    }

    private async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken) where T : class
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken)
                ?? throw new BillingUnavailableException();
        }
        catch (JsonException ex)
        {
            _logger.LogError("Maxio returned a response that could not be read: {Error}", ex.Message);
            throw new BillingUnavailableException(innerException: ex);
        }
    }

    /// <summary>Maxio reports errors as {"errors": ["..."]} or {"errors": {"field": "..."}}.</summary>
    private static IReadOnlyList<string> ParseErrors(string body)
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
                JsonValueKind.Array => errors.EnumerateArray().Select(e => e.ToString()).ToList(),
                JsonValueKind.Object => errors.EnumerateObject().Select(e => $"{e.Name}: {e.Value}").ToList(),
                _ => new[] { errors.ToString() }
            };
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private static bool IsReferenceTaken(string error) =>
        error.Contains("reference", StringComparison.OrdinalIgnoreCase)
        && (error.Contains("taken", StringComparison.OrdinalIgnoreCase)
            || error.Contains("unique", StringComparison.OrdinalIgnoreCase));

    private static BillingCustomer ToCustomer(MaxioCustomerResponse response) =>
        response.Customer is { } customer
            ? new BillingCustomer(customer.Id, customer.Reference ?? string.Empty)
            : throw new BillingUnavailableException();

    private static BillingSubscription ToSubscription(MaxioSubscription s) => new(
        s.Id,
        s.Customer?.Id ?? 0,
        s.State ?? "unknown",
        s.Reference,
        s.Product?.Handle,
        s.Product?.Name,
        s.ProductPriceInCents ?? s.Product?.PriceInCents ?? 0,
        s.Currency,
        s.Product?.Interval,
        s.Product?.IntervalUnit,
        s.PaymentCollectionMethod,
        s.CurrentPeriodEndsAt,
        s.NextAssessmentAt,
        s.ActivatedAt,
        s.CreatedAt,
        s.CancelAtEndOfPeriod ?? false);
}

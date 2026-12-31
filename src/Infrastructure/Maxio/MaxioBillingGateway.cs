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
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// <see cref="IBillingGateway"/> backed by the Maxio Advanced Billing REST API.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PageSize = 200;

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    private readonly MaxioOptions _options;
    private readonly MaxioSiteCache _siteCache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient http, IOptions<MaxioOptions> options, MaxioSiteCache siteCache,
        ILogger<MaxioBillingGateway> logger)
    {
        _http = http;
        _options = options.Value;
        _siteCache = siteCache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var site = await GetSiteAsync(cancellationToken);
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle!);
        var plans = new List<SubscriptionPlan>();

        for (var page = 1; ; page++)
        {
            var products = await GetAsync<List<ProductEnvelope>>(
                $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}", cancellationToken)
                ?? throw Misconfigured($"Product family '{_options.ProductFamilyHandle}' was not found.");

            plans.AddRange(products
                .Select(e => e.Product)
                .Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
                .Select(p => new SubscriptionPlan(p.Handle!, p.Name, p.Description, p.PriceInCents,
                    site.Currency, p.Interval, p.IntervalUnit, p.RequireCreditCard)));

            if (products.Count < PageSize)
            {
                return plans.OrderBy(p => p.PriceInCents).ThenBy(p => p.Handle, StringComparer.Ordinal).ToList();
            }
        }
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var envelope = await GetAsync<CustomerEnvelope>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

        return envelope is null ? null : new BillingCustomer(envelope.Customer.Id, reference);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer,
        CancellationToken cancellationToken)
    {
        var body = new CreateCustomerEnvelope(
            new CreateCustomerContract(customer.Reference, customer.FirstName, customer.LastName, customer.Email),
            NewUniquenessToken());

        var envelope = await PostAsync<CreateCustomerEnvelope, CustomerEnvelope>("customers.json", body, cancellationToken);
        return new BillingCustomer(envelope.Customer.Id, customer.Reference);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken)
    {
        var site = await GetSiteAsync(cancellationToken);
        var subscriptions = new List<CustomerSubscription>();

        // This list is paged (20 by default) although its reference page does not say so. Every page
        // is needed: a live subscription missed here would let the shopper subscribe twice.
        for (var page = 1; ; page++)
        {
            var envelopes = await GetAsync<List<SubscriptionEnvelope>>(
                $"customers/{customerId}/subscriptions.json?page={page}&per_page={PageSize}", cancellationToken)
                ?? throw new BillingUnavailableException("The billing customer no longer exists.");

            subscriptions.AddRange(envelopes.Select(e => ToSubscription(e.Subscription, site)));

            if (envelopes.Count < PageSize)
            {
                return subscriptions;
            }
        }
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(NewSubscription subscription,
        CancellationToken cancellationToken)
    {
        var site = await GetSiteAsync(cancellationToken);

        // No card is captured, so the subscription is billed by invoice. The default automatic
        // collection is refused for a priced plan when there is no payment method on file.
        // The name of that method depends on the site's invoicing architecture.
        var collectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";

        var body = new CreateSubscriptionEnvelope(
            new CreateSubscriptionContract(subscription.PlanHandle, subscription.CustomerId,
                subscription.Reference, collectionMethod),
            NewUniquenessToken());

        var envelope = await PostAsync<CreateSubscriptionEnvelope, SubscriptionEnvelope>(
            "subscriptions.json", body, cancellationToken);

        return ToSubscription(envelope.Subscription, site);
    }

    private static CustomerSubscription ToSubscription(SubscriptionContract s, SiteContract site) => new(
        s.Id,
        s.Reference,
        s.State,
        s.Product?.Handle,
        s.Product?.Name,
        s.ProductPriceInCents,
        s.Currency ?? site.Currency,
        s.Product?.Interval,
        s.Product?.IntervalUnit,
        SubscriptionStates.IsEnded(s.State) ? null : s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
        s.CreatedAt,
        s.CancelAtEndOfPeriod ?? false,
        s.PaymentCollectionMethod);

    // Makes Maxio reject a replay of this exact request (409) instead of applying it twice.
    private static string NewUniquenessToken() => Guid.NewGuid().ToString("N");

    private async Task<SiteContract> GetSiteAsync(CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var address = _http.BaseAddress!.AbsoluteUri;
        if (_siteCache.TryGet(address, out var cached))
        {
            return cached;
        }

        var site = (await GetAsync<SiteEnvelope>("site.json", cancellationToken))?.Site
            ?? throw Misconfigured("The billing site was not found.");

        _siteCache.Set(address, site);
        return site;
    }

    /// <summary>Returns null when the resource does not exist.</summary>
    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        return await SendAsync<T>(request, allowNotFound: true, cancellationToken);
    }

    private async Task<TResponse> PostAsync<TRequest, TResponse>(string path, TRequest body,
        CancellationToken cancellationToken) where TResponse : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(body, options: JsonOptions)
        };

        return (await SendAsync<TResponse>(request, allowNotFound: false, cancellationToken))!;
    }

    private async Task<T?> SendAsync<T>(HttpRequestMessage request, bool allowNotFound,
        CancellationToken cancellationToken) where T : class
    {
        EnsureConfigured();

        // Query strings carry customer references (which contain email addresses), so only the path is logged.
        var operation = $"{request.Method} {request.RequestUri!.OriginalString.Split('?')[0]}";

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "Maxio request {Operation} failed", operation);
            throw new BillingUnavailableException("The billing system could not be reached.", ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Maxio request {Operation} timed out", operation);
            throw new BillingUnavailableException("The billing system did not respond in time.", ex);
        }

        using (response)
        {
            if (response.IsSuccessStatusCode)
            {
                try
                {
                    return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
                        ?? throw new JsonException("The response body was empty.");
                }
                catch (JsonException ex)
                {
                    _logger.LogError(ex, "Maxio request {Operation} returned an unreadable response", operation);
                    throw new BillingUnavailableException("The billing system returned an unexpected response.", ex);
                }
            }

            if (response.StatusCode == HttpStatusCode.NotFound && allowNotFound)
            {
                return null;
            }

            var errors = await ReadErrorsAsync(response, cancellationToken);
            _logger.LogWarning("Maxio request {Operation} returned {StatusCode}: {Errors}",
                operation, (int)response.StatusCode, string.Join(" ", errors));

            throw response.StatusCode switch
            {
                HttpStatusCode.UnprocessableEntity => new BillingRejectedException(errors),
                HttpStatusCode.TooManyRequests => new BillingUnavailableException(
                    "The billing system is busy. Try again shortly.",
                    retryAfter: response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(1)),
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                    Misconfigured("The billing system refused the configured credentials."),
                _ => new BillingUnavailableException("The billing system could not process the request.")
            };
        }
    }

    // Errors arrive as {"errors": ["..."]} or, for some resources, {"errors": {"field": "..."}}.
    private static async Task<IReadOnlyList<string>> ReadErrorsAsync(HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("errors", out var errors))
            {
                return errors.ValueKind switch
                {
                    JsonValueKind.Array => errors.EnumerateArray().Select(e => e.ToString()).ToList(),
                    JsonValueKind.Object => errors.EnumerateObject().Select(p => $"{p.Name}: {p.Value}").ToList(),
                    _ => new[] { errors.ToString() }
                };
            }
        }
        catch (JsonException)
        {
            // Not every error response has a JSON body.
        }

        return new[] { $"HTTP {(int)response.StatusCode}" };
    }

    private void EnsureConfigured()
    {
        if (!_options.IsConfigured || _http.BaseAddress is null)
        {
            throw Misconfigured("Set Maxio:ApiKey, Maxio:ProductFamilyHandle and Maxio:Subdomain (or Maxio:BaseUrl).");
        }
    }

    // The detail is for operators; API clients only learn that billing is unavailable.
    private BillingUnavailableException Misconfigured(string detail)
    {
        _logger.LogError("Subscription billing is misconfigured. {Detail}", detail);
        return new BillingUnavailableException("Subscription billing is not available.");
    }
}

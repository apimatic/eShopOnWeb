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
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// <see cref="IBillingGateway"/> over the Maxio Advanced Billing HTTP API.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PageSize = 200;
    private const int MaxPages = 50;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient httpClient, IOptions<MaxioOptions> options, IMemoryCache cache,
        ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _cache = cache;
        _logger = logger;

        if (_options.IsConfigured)
        {
            _httpClient.BaseAddress = _options.ResolveBaseAddress();
            _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey!.Trim()}:X")));
            _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        }
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var site = await GetSiteAsync(cancellationToken);
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle!.Trim());
        var plans = new List<SubscriptionPlan>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var products = await GetAsync<List<ProductEnvelope>>(
                $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}", cancellationToken);
            if (products == null)
            {
                _logger.LogError("The configured Maxio product family does not exist on this site.");
                throw new BillingException(BillingFailure.Misconfigured, "Subscription billing is not set up correctly.");
            }

            plans.AddRange(products
                .Select(envelope => envelope.Product)
                .Where(product => product is { ArchivedAt: null } && !string.IsNullOrEmpty(product.Handle))
                .Select(product => new SubscriptionPlan(
                    product!.Handle!,
                    product.Name ?? product.Handle!,
                    product.Description,
                    product.PriceInCents,
                    site.Currency ?? string.Empty,
                    product.Interval,
                    product.IntervalUnit ?? string.Empty,
                    product.RequireCreditCard)));

            if (products.Count < PageSize)
            {
                break;
            }
        }

        return plans.OrderBy(plan => plan.PriceInCents).ThenBy(plan => plan.Handle).ToList();
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var envelope = await GetAsync<CustomerEnvelope>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

        if (envelope?.Customer is { } customer)
        {
            return new BillingCustomer(customer.Id, customer.Reference ?? reference);
        }

        // A wrong base address also answers 404. Reading the site (cached) proves the address is right,
        // so that a misconfiguration is not reported as "you have no subscriptions".
        await GetSiteAsync(cancellationToken);
        return null;
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var body = new CreateCustomerEnvelope(
            new CreateCustomerDto(customer.FirstName, customer.LastName, customer.Email, customer.Reference));
        var envelope = await PostAsync<CreateCustomerEnvelope, CustomerEnvelope>(
            "customers.json", body, customer.Reference, cancellationToken);

        var created = envelope.Customer ?? throw UnexpectedResponse();
        return new BillingCustomer(created.Id, created.Reference ?? customer.Reference);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var subscriptions = new List<CustomerSubscription>();

        // Paginated at 20 by default, although the endpoint's reference page lists no paging parameters.
        for (var page = 1; page <= MaxPages; page++)
        {
            var envelopes = await GetAsync<List<SubscriptionEnvelope>>(
                $"customers/{customerId}/subscriptions.json?page={page}&per_page={PageSize}", cancellationToken)
                ?? throw UnexpectedResponse();

            subscriptions.AddRange(envelopes
                .Where(envelope => envelope.Subscription != null)
                .Select(envelope => ToSubscription(envelope.Subscription!)));

            if (envelopes.Count < PageSize)
            {
                break;
            }
        }

        return subscriptions;
    }

    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var envelope = await GetAsync<SubscriptionEnvelope>(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

        return envelope?.Subscription is { } subscription ? ToSubscription(subscription) : null;
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var site = await GetSiteAsync(cancellationToken);

        // No card is captured, so the subscription must be billed by invoice; "automatic" collection is
        // refused without a payment method. The name of invoice billing depends on the site's architecture.
        var collectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
        var body = new CreateSubscriptionEnvelope(
            new CreateSubscriptionDto(planHandle, customerId, reference, collectionMethod));
        var envelope = await PostAsync<CreateSubscriptionEnvelope, SubscriptionEnvelope>(
            "subscriptions.json", body, reference, cancellationToken);

        return ToSubscription(envelope.Subscription ?? throw UnexpectedResponse());
    }

    private static CustomerSubscription ToSubscription(SubscriptionDto subscription) => new(
        subscription.Id,
        subscription.State ?? "unknown",
        subscription.Product?.Handle,
        subscription.Product?.Name,
        subscription.ProductPriceInCents,
        subscription.Currency ?? string.Empty,
        subscription.Product?.Interval,
        subscription.Product?.IntervalUnit,
        subscription.NextAssessmentAt,
        subscription.CurrentPeriodEndsAt,
        subscription.CreatedAt,
        subscription.CancelAtEndOfPeriod ?? false,
        subscription.PaymentCollectionMethod);

    private async Task<SiteDto> GetSiteAsync(CancellationToken cancellationToken)
    {
        var cacheKey = $"maxio-site:{_httpClient.BaseAddress}";
        if (_cache.TryGetValue(cacheKey, out SiteDto? cached) && cached != null)
        {
            return cached;
        }

        var envelope = await GetAsync<SiteEnvelope>("site.json", cancellationToken);
        var site = envelope?.Site ?? throw UnexpectedResponse();
        _cache.Set(cacheKey, site, TimeSpan.FromMinutes(10));
        return site;
    }

    /// <summary>Returns null on 404.</summary>
    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, reference: null, cancellationToken);
        return await ReadAsync<T>(response, cancellationToken);
    }

    private async Task<TResponse> PostAsync<TRequest, TResponse>(string path, TRequest body, string reference,
        CancellationToken cancellationToken) where TResponse : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(body, options: Json)
        };
        using var response = await SendAsync(request, cancellationToken);

        await EnsureSuccessAsync(response, reference, cancellationToken);
        return await ReadAsync<TResponse>(response, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogError(ex, "Maxio {Method} request did not complete.", request.Method);
            throw new BillingException(BillingFailure.Unavailable,
                "The billing service did not respond. Please try again shortly.", ex);
        }
    }

    private async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken) where T : class
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken) ?? throw UnexpectedResponse();
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Maxio returned a body that could not be parsed.");
            throw UnexpectedResponse(ex);
        }
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage response, string? reference,
        CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var status = response.StatusCode;
        var errors = await ReadErrorsAsync(response, cancellationToken);

        // Only a refused write is about what the caller asked for. A 422 on a read means the billing account
        // itself is blocked, which is reported like any other outage, without echoing the details.
        if (status == HttpStatusCode.UnprocessableEntity && reference != null)
        {
            if (errors.Any(IsDuplicateReference))
            {
                throw new DuplicateBillingReferenceException(reference);
            }

            _logger.LogWarning("Maxio rejected a request: {Errors}", string.Join(" ", errors));
            throw new BillingException(BillingFailure.Rejected, errors.Count > 0
                ? string.Join(" ", errors)
                : "The billing service rejected the request.");
        }

        _logger.LogError("Maxio request failed with status {StatusCode}: {Errors}", (int)status, string.Join(" ", errors));

        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new BillingException(BillingFailure.Misconfigured, "Subscription billing is not set up correctly.");
        }

        throw new BillingException(BillingFailure.Unavailable,
            "The billing service is temporarily unavailable. Please try again shortly.");
    }

    private static bool IsDuplicateReference(string error) =>
        error.StartsWith("Reference:", StringComparison.OrdinalIgnoreCase)
        && (error.Contains("unique", StringComparison.OrdinalIgnoreCase)
            || error.Contains("taken", StringComparison.OrdinalIgnoreCase));

    private static async Task<IReadOnlyList<string>> ReadErrorsAsync(HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("errors", out var errors))
            {
                // Maxio uses both ["message", ...] and {"field": "message" | ["message"]} shapes.
                if (errors.ValueKind == JsonValueKind.Array)
                {
                    return errors.EnumerateArray().Select(e => e.ToString()).ToList();
                }

                if (errors.ValueKind == JsonValueKind.Object)
                {
                    return errors.EnumerateObject().Select(e => $"{e.Name}: {e.Value}").ToList();
                }
            }
        }
        catch (JsonException)
        {
            // Some failures (for example 401) return plain text or HTML.
        }

        return Array.Empty<string>();
    }

    private void EnsureConfigured()
    {
        if (!_options.IsConfigured)
        {
            _logger.LogError("Maxio is not configured: set Maxio:ApiKey, Maxio:ProductFamilyHandle and Maxio:Subdomain (or Maxio:BaseUrl).");
            throw new BillingException(BillingFailure.Misconfigured, "Subscription billing is not configured.");
        }
    }

    private static BillingException UnexpectedResponse(Exception? inner = null) =>
        new(BillingFailure.Unavailable, "The billing service returned an unexpected response.", inner);
}

using System;
using System.Collections.Generic;
using System.IO;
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

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Client for the Maxio Advanced Billing API, written against the OpenAPI document in maxio-spec/maxio/openapi.yaml.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PAGE_SIZE = 200; // The spec's maximum
    private const string SITE_CACHE_KEY = "maxio-site";

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient httpClient,
        IOptions<MaxioOptions> options,
        IMemoryCache cache,
        ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _cache = cache;
        _logger = logger;
    }

    // listProductsForProductFamily
    public async Task<IReadOnlyList<BillingPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle!);
        var products = new List<MaxioProduct>();
        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{family}/products.json?page={page}&per_page={PAGE_SIZE}";
            var batch = await GetAsync<List<ProductResponse>>(path, cancellationToken);
            products.AddRange(batch.Select(p => p.Product));
            if (batch.Count < PAGE_SIZE)
            {
                break;
            }
        }

        var site = await GetSiteAsync(cancellationToken);

        // Products without a handle can't be referred to in a stable way, so they are not offered.
        return products
            .Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
            .Select(p => new BillingPlan
            {
                Id = p.Id,
                Handle = p.Handle!,
                Name = p.Name ?? p.Handle!,
                Description = p.Description,
                PriceInCents = p.PriceInCents ?? 0,
                Currency = site?.Currency,
                Interval = p.Interval ?? 1,
                IntervalUnit = p.IntervalUnit,
                SetupFeeInCents = p.InitialChargeInCents,
                TrialPriceInCents = p.TrialPriceInCents,
                TrialInterval = p.TrialInterval,
                TrialIntervalUnit = p.TrialIntervalUnit,
                RequiresPaymentMethod = p.RequireCreditCard ?? false
            })
            .ToList();
    }

    // readCustomerByReference
    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await FindAsync<CustomerResponse>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return response is null ? null : new BillingCustomer(response.Customer.Id, reference);
    }

    // createCustomer
    public async Task<BillingCustomer> CreateCustomerAsync(string reference, string firstName, string lastName,
        string email, CancellationToken cancellationToken = default)
    {
        var request = new CreateCustomerRequest(new CreateCustomer(firstName, lastName, email, reference));
        var response = await PostAsync<CreateCustomerRequest, CustomerResponse>("customers.json", request, cancellationToken);
        return new BillingCustomer(response.Customer.Id, reference);
    }

    // listCustomerSubscriptions
    public async Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        var response = await GetAsync<List<SubscriptionResponse>>($"customers/{customerId}/subscriptions.json", cancellationToken);
        return response.Select(s => ToSubscription(s.Subscription)).ToList();
    }

    // findSubscription
    public async Task<BillingSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await FindAsync<SubscriptionResponse>(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return response is null ? null : ToSubscription(response.Subscription);
    }

    // createSubscription
    public async Task<BillingSubscription> CreateSubscriptionAsync(string reference, long customerId, string planHandle,
        CancellationToken cancellationToken = default)
    {
        // There is no payment method on file, so the shopper has to be invoiced: with the default, "automatic", Maxio
        // tries to charge the first period right away and refuses the subscription. Per the spec's Collection-Method,
        // invoicing is called "remittance", except on legacy sites that don't have relationship invoicing.
        var site = await GetSiteAsync(cancellationToken);
        var collectionMethod = site?.RelationshipInvoicingEnabled == false ? "invoice" : "remittance";

        var request = new CreateSubscriptionRequest(new CreateSubscription(planHandle, customerId, reference, collectionMethod));
        var response = await PostAsync<CreateSubscriptionRequest, SubscriptionResponse>("subscriptions.json", request, cancellationToken);
        return ToSubscription(response.Subscription);
    }

    /// <summary>
    /// readSite. Its details only refine the result, so a failure here doesn't fail the operation.
    /// </summary>
    private async Task<MaxioSite?> GetSiteAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(SITE_CACHE_KEY, out MaxioSite? cached))
        {
            return cached;
        }

        try
        {
            var response = await GetAsync<SiteResponse>("site.json", cancellationToken);
            return _cache.Set(SITE_CACHE_KEY, response.Site, TimeSpan.FromHours(1));
        }
        catch (Exception ex) when (ex is BillingUnavailableException or BillingRejectedException)
        {
            _logger.LogWarning(ex, "Could not read the Maxio site; continuing without its currency and invoicing settings");
            return null;
        }
    }

    private static BillingSubscription ToSubscription(MaxioSubscription subscription) => new()
    {
        Id = subscription.Id,
        Reference = subscription.Reference,
        State = subscription.State ?? "unknown",
        PlanId = subscription.Product?.Id,
        PlanHandle = subscription.Product?.Handle,
        PlanName = subscription.Product?.Name,
        // The price this subscription is on, which may differ from the plan's current price
        PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0,
        Currency = subscription.Currency,
        Interval = subscription.Product?.Interval,
        IntervalUnit = subscription.Product?.IntervalUnit,
        CreatedAt = subscription.CreatedAt?.ToUniversalTime(),
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt?.ToUniversalTime(),
        NextAssessmentAt = subscription.NextAssessmentAt?.ToUniversalTime(),
        CanceledAt = subscription.CanceledAt?.ToUniversalTime(),
        CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false
    };

    private async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
        => await SendAsync<T>(new HttpRequestMessage(HttpMethod.Get, path), false, cancellationToken)
            ?? throw new InvalidOperationException("Unreachable: a missing resource is an error for this request.");

    private Task<T?> FindAsync<T>(string path, CancellationToken cancellationToken) where T : class
        => SendAsync<T>(new HttpRequestMessage(HttpMethod.Get, path), true, cancellationToken);

    private async Task<TResponse> PostAsync<TRequest, TResponse>(string path, TRequest body, CancellationToken cancellationToken)
        where TResponse : class
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body, options: _jsonOptions) };
        return await SendAsync<TResponse>(request, false, cancellationToken)
            ?? throw new InvalidOperationException("Unreachable: a missing resource is an error for this request.");
    }

    /// <returns>The response body, or null if <paramref name="allowNotFound"/> is set and the resource doesn't exist.</returns>
    private async Task<T?> SendAsync<T>(HttpRequestMessage request, bool allowNotFound, CancellationToken cancellationToken)
        where T : class
    {
        // Query strings are left out of messages, as they are unnecessary noise in logs.
        var operation = $"{request.Method} {request.RequestUri!.OriginalString.Split('?')[0]}";
        try
        {
            using (request)
            using (var response = await _httpClient.SendAsync(request, cancellationToken))
            {
                if (response.IsSuccessStatusCode)
                {
                    return await response.Content.ReadFromJsonAsync<T>(_jsonOptions, cancellationToken)
                        ?? throw new BillingUnavailableException($"Maxio returned an empty response to {operation}");
                }

                if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }

                var errors = ParseErrors(await response.Content.ReadAsStringAsync(cancellationToken));
                if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
                {
                    throw new BillingRejectedException(errors.Length > 0 ? errors : new[] { "The billing system rejected the request." });
                }

                throw new BillingUnavailableException(
                    $"Maxio answered {operation} with status {(int)response.StatusCode}. {string.Join(" ", errors)}".TrimEnd());
            }
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingUnavailableException($"Maxio did not answer {operation} in time", ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new BillingUnavailableException($"Maxio could not be reached for {operation}", ex);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new BillingUnavailableException($"Maxio returned an unreadable response to {operation}", ex);
        }
    }

    /// <summary>
    /// Flattens the shapes of "errors" the spec allows: a string, a list of strings, or a map of field to either.
    /// </summary>
    private static string[] ParseErrors(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("errors", out var errors)
                    ? Flatten(errors).ToArray()
                    : Array.Empty<string>();
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }

        static IEnumerable<string> Flatten(JsonElement element) => element.ValueKind switch
        {
            JsonValueKind.String => new[] { element.GetString()! },
            JsonValueKind.Array => element.EnumerateArray().SelectMany(Flatten),
            JsonValueKind.Object => element.EnumerateObject().SelectMany(p => Flatten(p.Value).Select(e => $"{p.Name}: {e}")),
            _ => Enumerable.Empty<string>()
        };
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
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
/// Maxio Advanced Billing over its HTTP API.
/// </summary>
public class MaxioBillingGateway : ISubscriptionBillingGateway
{
    private const int PageSize = 200;
    private const int MaxPages = 50;
    private static readonly TimeSpan SiteCacheDuration = TimeSpan.FromMinutes(10);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _client;
    private readonly MaxioOptions _options;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient client,
        IOptions<MaxioOptions> options,
        IMemoryCache cache,
        ILogger<MaxioBillingGateway> logger)
    {
        _client = client;
        _options = options.Value;
        _cache = cache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var familyHandle = _options.ProductFamilyHandle!;
        var site = await GetSiteAsync(cancellationToken);
        var plans = new List<SubscriptionPlan>();

        for (var page = 1; page <= MaxPages; page++)
        {
            var products = await SendAsync<List<MaxioProductEnvelope>>(HttpMethod.Get,
                $"product_families/handle:{Uri.EscapeDataString(familyHandle)}/products.json?page={page}&per_page={PageSize}",
                body: null, cancellationToken, allowNotFound: true);
            if (products is null)
            {
                var message = $"The billing site has no product family with handle '{familyHandle}'.";
                _logger.LogError("{Message}", message);
                throw new BillingConfigurationException(message);
            }

            plans.AddRange(products
                .Select(e => e.Product)
                .Where(p => p is { ArchivedAt: null } && !string.IsNullOrEmpty(p.Handle))
                .Select(p => new SubscriptionPlan(
                    p!.Handle!,
                    p.Name ?? p.Handle!,
                    string.IsNullOrWhiteSpace(p.Description) ? null : p.Description,
                    p.PriceInCents,
                    site.Currency!,
                    p.Interval,
                    p.IntervalUnit ?? string.Empty,
                    p.RequireCreditCard,
                    p.InitialChargeInCents,
                    p.TrialInterval,
                    p.TrialInterval is null ? null : p.TrialIntervalUnit)));

            if (products.Count < PageSize) break;
        }

        return plans.OrderBy(p => p.PriceInCents).ThenBy(p => p.Handle, StringComparer.Ordinal).ToList();
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var envelope = await SendAsync<MaxioCustomerEnvelope>(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            body: null, cancellationToken, allowNotFound: true);

        return envelope is null ? null : ToCustomer(envelope);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer,
        CancellationToken cancellationToken)
    {
        var envelope = await SendAsync<MaxioCustomerEnvelope>(HttpMethod.Post,
            "customers.json",
            new MaxioCreateCustomerEnvelope(new MaxioCreateCustomer(
                customer.FirstName, customer.LastName, customer.Email, customer.Reference)),
            cancellationToken);

        return ToCustomer(envelope!);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken)
    {
        var envelopes = await SendAsync<List<MaxioSubscriptionEnvelope>>(HttpMethod.Get,
            $"customers/{customerId}/subscriptions.json",
            body: null, cancellationToken);

        return envelopes!.Select(ToSubscription).ToList();
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(NewSubscription subscription,
        CancellationToken cancellationToken)
    {
        var site = await GetSiteAsync(cancellationToken);

        // No card is captured, so the shopper is invoiced. Maxio calls that "remittance" on sites using
        // Relationship Invoicing and "invoice" on the older Statements architecture.
        var collectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";

        var envelope = await SendAsync<MaxioSubscriptionEnvelope>(HttpMethod.Post,
            "subscriptions.json",
            new MaxioCreateSubscriptionEnvelope(new MaxioCreateSubscription(
                subscription.PlanHandle, subscription.CustomerId, collectionMethod, subscription.Reference)),
            cancellationToken);

        return ToSubscription(envelope!);
    }

    private async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        EnsureConfigured();
        var cacheKey = $"maxio-site:{_client.BaseAddress}";
        if (_cache.TryGetValue(cacheKey, out MaxioSite? cached)) return cached!;

        var envelope = await SendAsync<MaxioSiteEnvelope>(HttpMethod.Get, "site.json", body: null, cancellationToken);
        var site = envelope!.Site is { Currency.Length: > 0 } s ? s : throw UnexpectedResponse();

        _cache.Set(cacheKey, site, SiteCacheDuration);
        return site;
    }

    private static BillingCustomer ToCustomer(MaxioCustomerEnvelope envelope) =>
        envelope.Customer is { Id: > 0 } customer
            ? new BillingCustomer(customer.Id, customer.Reference ?? string.Empty)
            : throw UnexpectedResponse();

    private static CustomerSubscription ToSubscription(MaxioSubscriptionEnvelope envelope)
    {
        if (envelope.Subscription is not { Id: > 0, State.Length: > 0 } s) throw UnexpectedResponse();

        return new CustomerSubscription(
            s.Id,
            s.State,
            s.Reference,
            s.Product?.Handle ?? string.Empty,
            s.Product?.Name ?? string.Empty,
            s.ProductPriceInCents,
            s.Currency ?? string.Empty,
            s.Product?.Interval ?? 0,
            s.Product?.IntervalUnit ?? string.Empty,
            s.NextAssessmentAt,
            s.CurrentPeriodEndsAt,
            s.ActivatedAt,
            s.CanceledAt,
            s.CreatedAt,
            s.CancelAtEndOfPeriod ?? false,
            s.PaymentCollectionMethod);
    }

    private void EnsureConfigured()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(_options.ApiKey)) missing.Add("Maxio:ApiKey");
        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle)) missing.Add("Maxio:ProductFamilyHandle");
        if (_client.BaseAddress is null) missing.Add("Maxio:Subdomain (or a valid Maxio:BaseUrl)");

        if (missing.Count == 0) return;

        var message = $"Subscription billing is not configured. Missing: {string.Join(", ", missing)}.";
        _logger.LogError("{Message}", message);
        throw new BillingConfigurationException(message);
    }

    /// <returns>Null only for a 404 when <paramref name="allowNotFound"/> is set.</returns>
    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body,
        CancellationToken cancellationToken, bool allowNotFound = false) where T : class
    {
        EnsureConfigured();

        using var request = new HttpRequestMessage(method, path);
        // The API key is the basic-auth user name; the password is a literal "x".
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: Json);
        }

        // Query strings can carry shopper identifiers, so only the path is logged.
        var route = path.Split('?')[0];
        var timer = Stopwatch.StartNew();
        try
        {
            using var response = await _client.SendAsync(request, cancellationToken);
            _logger.LogInformation("Maxio {Method} {Route} returned {StatusCode} in {ElapsedMs} ms",
                method, route, (int)response.StatusCode, timer.ElapsedMilliseconds);

            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken)
                    ?? throw UnexpectedResponse();
            }

            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return null;

            throw await ToExceptionAsync(response, method, route, cancellationToken);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Maxio {Method} {Route} returned a body that could not be read", method, route);
            throw new BillingUnavailableException("The billing system returned an unexpected response.",
                innerException: ex);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "Maxio {Method} {Route} failed to connect", method, route);
            throw new BillingUnavailableException("The billing system could not be reached.", innerException: ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError("Maxio {Method} {Route} timed out after {ElapsedMs} ms",
                method, route, timer.ElapsedMilliseconds);
            throw new BillingUnavailableException("The billing system did not respond in time.", innerException: ex);
        }
    }

    private async Task<BillingException> ToExceptionAsync(HttpResponseMessage response, HttpMethod method,
        string route, CancellationToken cancellationToken)
    {
        var status = response.StatusCode;
        var errors = ReadErrors(await response.Content.ReadAsStringAsync(cancellationToken));
        _logger.LogWarning("Maxio {Method} {Route} failed with {StatusCode}: {Errors}",
            method, route, (int)status, string.Join(" | ", errors));

        return status switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                new BillingConfigurationException("The billing system refused the configured API credentials."),
            HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict or HttpStatusCode.BadRequest =>
                new BillingRejectedException(errors),
            HttpStatusCode.TooManyRequests =>
                new BillingUnavailableException("The billing system is rate limiting requests.",
                    response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(1)),
            _ => new BillingUnavailableException($"The billing system failed with status {(int)status}.")
        };
    }

    // Errors usually arrive as {"errors":["..."]}, but some resources use an object keyed by field.
    private static IReadOnlyList<string> ReadErrors(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return Array.Empty<string>();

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
                JsonValueKind.Object => errors.EnumerateObject().Select(p => $"{p.Name}: {p.Value}").ToList(),
                _ => new[] { errors.ToString() }
            };
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private static BillingUnavailableException UnexpectedResponse() =>
        new("The billing system returned an unexpected response.");
}

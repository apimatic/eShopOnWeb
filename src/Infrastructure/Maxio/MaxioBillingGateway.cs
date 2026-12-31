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
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Maxio Advanced Billing client, written against maxio-spec/maxio/openapi.yaml.
/// Each public method names the spec operation it calls.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PRODUCTS_PER_PAGE = 200;
    private const string UNAVAILABLE_MESSAGE = "The billing system is temporarily unavailable. Please try again.";
    private const string FAILURE_MESSAGE = "The billing system could not process the request.";
    private static readonly TimeSpan _siteCacheDuration = TimeSpan.FromHours(1);

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly IOptions<MaxioOptions> _options;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient httpClient, IOptions<MaxioOptions> options, IMemoryCache cache,
        ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _options = options;
        _cache = cache;
        _logger = logger;
    }

    /// <summary>listProductsForProductFamily, readSite</summary>
    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var family = Uri.EscapeDataString(GetOptions().ProductFamilyHandle!);
        var siteTask = GetSiteAsync(cancellationToken);

        var products = new List<MaxioProduct>();
        int received;
        var page = 1;
        do
        {
            var responses = await SendAsync<List<ProductResponse>>(HttpMethod.Get,
                $"product_families/handle:{family}/products.json?page={page++}&per_page={PRODUCTS_PER_PAGE}",
                null, cancellationToken);
            received = responses.Count;
            products.AddRange(responses.Select(r => r.Product).OfType<MaxioProduct>());
        } while (received == PRODUCTS_PER_PAGE);

        var currency = (await siteTask)?.Currency;
        // Without a handle there is no stable way to refer to a product, so it cannot be offered.
        return products
            .Where(p => p.ArchivedAt is null && !string.IsNullOrEmpty(p.Handle))
            .Select(p => ToPlan(p, currency))
            .ToList();
    }

    /// <summary>readCustomerByReference</summary>
    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await FindAsync<CustomerResponse>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return response is null ? null : new BillingCustomer(Required(response.Customer).Id, reference);
    }

    /// <summary>createCustomer</summary>
    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken)
    {
        var body = new CreateCustomerRequest(
            new CreateCustomer(customer.FirstName, customer.LastName, customer.Email, customer.Reference));
        var response = await SendAsync<CustomerResponse>(HttpMethod.Post, "customers.json", body, cancellationToken);
        var created = Required(response.Customer);
        _logger.LogInformation("Created Maxio customer {CustomerId} with reference {Reference}", created.Id, customer.Reference);
        return new BillingCustomer(created.Id, customer.Reference);
    }

    /// <summary>listCustomerSubscriptions</summary>
    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        var responses = await SendAsync<List<SubscriptionResponse>>(HttpMethod.Get,
            $"customers/{customerId}/subscriptions.json", null, cancellationToken);
        return responses.Select(r => ToSubscription(Required(r.Subscription))).ToList();
    }

    /// <summary>findSubscription</summary>
    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken)
    {
        var response = await FindAsync<SubscriptionResponse>(
            $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return response is null ? null : ToSubscription(Required(response.Subscription));
    }

    /// <summary>createSubscription, readSite</summary>
    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference,
        CancellationToken cancellationToken)
    {
        // No payment method is captured, and Maxio refuses "automatic" collection without one, so the
        // subscription is invoiced. The name of that method depends on the site's invoicing architecture.
        var site = await GetSiteAsync(cancellationToken);
        var collectionMethod = site?.RelationshipInvoicingEnabled == false ? "invoice" : "remittance";

        var body = new CreateSubscriptionRequest(new CreateSubscription(customerId, planHandle, reference, collectionMethod));
        var response = await SendAsync<SubscriptionResponse>(HttpMethod.Post, "subscriptions.json", body, cancellationToken);
        var created = ToSubscription(Required(response.Subscription));
        _logger.LogInformation("Created Maxio subscription {SubscriptionId} to {PlanHandle} for customer {CustomerId}",
            created.Id, planHandle, customerId);
        return created;
    }

    /// <summary>
    /// Site settings rarely change and only refine other results, so they are cached, and a failure to read
    /// them yields null rather than failing the operation at hand.
    /// </summary>
    private async Task<MaxioSite?> GetSiteAsync(CancellationToken cancellationToken)
    {
        var cacheKey = $"maxio-site:{GetOptions().GetBaseAddress()}";
        if (_cache.TryGetValue(cacheKey, out MaxioSite? cached))
        {
            return cached;
        }

        try
        {
            var response = await SendAsync<SiteResponse>(HttpMethod.Get, "site.json", null, cancellationToken);
            return _cache.Set(cacheKey, Required(response.Site), _siteCacheDuration);
        }
        catch (BillingException ex)
        {
            _logger.LogWarning(ex, "Could not read the Maxio site settings; continuing without them");
            return null;
        }
    }

    private async Task<T?> FindAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        using var response = await SendAsync(HttpMethod.Get, path, null, cancellationToken);
        return response.StatusCode == HttpStatusCode.NotFound
            ? null
            : await ReadAsync<T>(response, cancellationToken);
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
        where T : class
    {
        using var response = await SendAsync(method, path, body, cancellationToken);
        return await ReadAsync<T>(response, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body,
        CancellationToken cancellationToken)
    {
        var options = GetOptions();
        using var request = new HttpRequestMessage(method, new Uri(options.GetBaseAddress(), path));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        // BasicAuth security scheme: the API key is the user name, the password is a literal "x".
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey}:x")));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: _jsonOptions);
        }

        try
        {
            return await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (Exception ex) when (IsTransportFailure(ex, cancellationToken))
        {
            _logger.LogError(ex, "Maxio could not be reached for {Method} {Path}", method, GetLoggablePath(request));
            throw new BillingUnavailableException(UNAVAILABLE_MESSAGE, ex);
        }
    }

    private async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken) where T : class
    {
        var statusCode = (int)response.StatusCode;
        var method = response.RequestMessage?.Method;
        var path = GetLoggablePath(response.RequestMessage);
        try
        {
            if (response.IsSuccessStatusCode)
            {
                return Required(await response.Content.ReadFromJsonAsync<T>(_jsonOptions, cancellationToken));
            }

            if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                var errors = ParseErrors(await response.Content.ReadAsStringAsync(cancellationToken));
                _logger.LogWarning("Maxio rejected {Method} {Path}: {Errors}", method, path, errors);
                throw new BillingRejectedException(errors);
            }
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Maxio sent an unreadable {StatusCode} response to {Method} {Path}", statusCode, method, path);
            throw new BillingException(FAILURE_MESSAGE, ex);
        }
        catch (Exception ex) when (IsTransportFailure(ex, cancellationToken))
        {
            _logger.LogError(ex, "The connection to Maxio broke during {Method} {Path}", method, path);
            throw new BillingUnavailableException(UNAVAILABLE_MESSAGE, ex);
        }

        // 401/403 point to Maxio:ApiKey, 404 to Maxio:Subdomain or Maxio:ProductFamilyHandle.
        _logger.LogError("Maxio answered {StatusCode} to {Method} {Path}", statusCode, method, path);
        throw statusCode >= 500 || response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout
            ? new BillingUnavailableException(UNAVAILABLE_MESSAGE)
            : new BillingException(FAILURE_MESSAGE);
    }

    private MaxioOptions GetOptions()
    {
        try
        {
            return _options.Value;
        }
        catch (OptionsValidationException ex)
        {
            _logger.LogError("Subscription billing is not configured: {Failures}", ex.Failures);
            throw new BillingUnavailableException("Subscription billing is not configured.", ex);
        }
    }

    private static bool IsTransportFailure(Exception exception, CancellationToken cancellationToken) =>
        exception is HttpRequestException or TimeoutException or System.IO.IOException
        || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    private static string? GetLoggablePath(HttpRequestMessage? request) => request?.RequestUri?.AbsolutePath;

    private T Required<T>(T? value) where T : class
    {
        if (value is null)
        {
            _logger.LogError("A Maxio response lacks the expected {Type}", typeof(T).Name);
            throw new BillingException(FAILURE_MESSAGE);
        }
        return value;
    }

    /// <summary>
    /// The spec allows "errors" to be a list of messages or, for customers, an object of messages by field.
    /// </summary>
    private static List<string> ParseErrors(string body)
    {
        using var document = JsonDocument.Parse(body);
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("errors", out var errors))
        {
            return new List<string>();
        }

        return errors.ValueKind switch
        {
            JsonValueKind.Array => errors.EnumerateArray().Select(e => e.ToString()).ToList(),
            JsonValueKind.Object => errors.EnumerateObject().Select(e => $"{e.Name}: {e.Value}").ToList(),
            _ => new List<string> { errors.ToString() }
        };
    }

    private static SubscriptionPlan ToPlan(MaxioProduct product, string? currency) => new(
        product.Handle!,
        product.Name ?? product.Handle!,
        product.Description,
        FromCents(product.PriceInCents ?? 0),
        currency,
        product.Interval ?? 1,
        product.IntervalUnit ?? "month",
        product.InitialChargeInCents is > 0 ? FromCents(product.InitialChargeInCents.Value) : null,
        product.TrialInterval is > 0
            ? new PlanTrial(FromCents(product.TrialPriceInCents ?? 0), product.TrialInterval.Value, product.TrialIntervalUnit ?? "month")
            : null,
        product.RequireCreditCard ?? false);

    private CustomerSubscription ToSubscription(MaxioSubscription subscription)
    {
        var state = Required(subscription.State);
        var cancelsAtPeriodEnd = subscription.CancelAtEndOfPeriod ?? false;
        // Maxio keeps reporting an assessment date on subscriptions it will no longer bill.
        var willBill = !cancelsAtPeriodEnd && !SubscriptionStates.IsEnded(state) && state != SubscriptionStates.OnHold;

        return new CustomerSubscription(
            subscription.Id,
            subscription.Reference,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            FromCents(subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0),
            subscription.Currency,
            subscription.Product?.Interval,
            subscription.Product?.IntervalUnit,
            state,
            willBill ? subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt : null,
            cancelsAtPeriodEnd,
            subscription.CreatedAt);
    }

    private static decimal FromCents(long cents) => cents / 100m;
}

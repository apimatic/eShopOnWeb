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
/// Maxio Advanced Billing implementation of <see cref="IBillingGateway"/>, written against the
/// OpenAPI specification in <c>maxio-spec/</c>.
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

    private readonly HttpClient _http;
    private readonly MaxioOptions _options;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient http, IOptions<MaxioOptions> options, IMemoryCache cache,
        ILogger<MaxioBillingGateway> logger)
    {
        _http = http;
        _options = options.Value;
        _cache = cache;
        _logger = logger;
    }

    // GET /product_families/{product_family_id}/products.json
    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var site = await GetSiteAsync(cancellationToken);
        // The spec allows the family's handle, prefixed "handle:", in place of its id.
        var family = "handle:" + Uri.EscapeDataString(_options.ProductFamilyHandle!.Trim());

        var plans = new List<SubscriptionPlan>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var products = await SendAsync<List<ProductResponse>>(HttpMethod.Get,
                $"product_families/{family}/products.json?page={page}&per_page={PageSize}", body: null,
                notFoundIsNull: true, cancellationToken);
            if (products is null)
            {
                _logger.LogError("Maxio has no product family with the configured handle.");
                throw new BillingNotConfiguredException("The configured Maxio product family does not exist.");
            }

            plans.AddRange(products
                .Select(p => p.Product)
                .Where(p => p is { ArchivedAt: null } && !string.IsNullOrEmpty(p.Handle))
                .Select(p => ToPlan(p!, site.Currency)));

            if (products.Count < PageSize)
            {
                break;
            }
        }

        return plans;
    }

    // GET /customers/lookup.json?reference=
    public async Task<long?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var response = await SendAsync<CustomerResponse>(HttpMethod.Get,
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", body: null,
            notFoundIsNull: true, cancellationToken);

        return response?.Customer?.Id;
    }

    // POST /customers.json
    public async Task<long> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var request = new CreateCustomerRequest(
            new CreateCustomer(customer.FirstName, customer.LastName, customer.Email, customer.Reference));
        var response = await SendAsync<CustomerResponse>(HttpMethod.Post, "customers.json", request,
            notFoundIsNull: false, cancellationToken);

        var id = response?.Customer?.Id ?? throw UnexpectedResponse();
        _logger.LogInformation("Created Maxio customer {CustomerId}.", id);
        return id;
    }

    // GET /customers/{customer_id}/subscriptions.json
    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var response = await SendAsync<List<SubscriptionResponse>>(HttpMethod.Get,
            $"customers/{customerId}/subscriptions.json", body: null, notFoundIsNull: false, cancellationToken);

        return (response ?? throw UnexpectedResponse())
            .Where(s => s.Subscription is not null)
            .Select(s => ToSubscription(s.Subscription!))
            .ToList();
    }

    // POST /subscriptions.json
    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var site = await GetSiteAsync(cancellationToken);

        // No card is captured here, so bill by invoice. Automatic collection would be refused with
        // "No payment method was on file". Per the spec's Collection-Method, sites on Relationship
        // Invoicing call this "remittance" and legacy Statements sites call it "invoice".
        var collectionMethod = site.RelationshipInvoicing ? "remittance" : "invoice";
        var request = new CreateSubscriptionRequest(
            new CreateSubscription(planHandle, customerId, reference, collectionMethod));
        var response = await SendAsync<SubscriptionResponse>(HttpMethod.Post, "subscriptions.json", request,
            notFoundIsNull: false, cancellationToken);

        var subscription = ToSubscription(response?.Subscription ?? throw UnexpectedResponse());
        _logger.LogInformation("Created Maxio subscription {SubscriptionId} for customer {CustomerId} on plan {PlanHandle}.",
            subscription.Id, customerId, planHandle);
        return subscription;
    }

    // GET /site.json. Cached, keyed by the site's address.
    private async Task<(string Currency, bool RelationshipInvoicing)> GetSiteAsync(CancellationToken cancellationToken)
    {
        var key = $"maxio-site:{_http.BaseAddress}";
        if (_cache.TryGetValue(key, out (string, bool) cached))
        {
            return cached;
        }

        var response = await SendAsync<SiteResponse>(HttpMethod.Get, "site.json", body: null,
            notFoundIsNull: false, cancellationToken);
        var model = response?.Site ?? throw UnexpectedResponse();
        var site = (model.Currency ?? throw UnexpectedResponse(), model.RelationshipInvoicingEnabled ?? true);

        return _cache.Set(key, site, TimeSpan.FromMinutes(10));
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body, bool notFoundIsNull,
        CancellationToken cancellationToken) where T : class
    {
        // Query strings carry user names, so only the path is logged.
        var logPath = path.Split('?')[0];

        using var request = new HttpRequestMessage(method, path);
        // The spec's BasicAuth scheme: the API key is the user name and "x" the password.
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey!.Trim()}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: Json);
        }

        try
        {
            using var response = await _http.SendAsync(request, cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken);
            }

            if (notFoundIsNull && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            throw await ToExceptionAsync(method, logPath, response, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Maxio {Method} {Path} could not be sent.", method, logPath);
            throw new BillingUnavailableException("The billing service could not be reached. Please try again.", ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Maxio {Method} {Path} timed out.", method, logPath);
            throw new BillingUnavailableException("The billing service did not respond in time. Please try again.", ex);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Maxio {Method} {Path} returned a body that could not be read.", method, logPath);
            throw new BillingProviderException("The billing service returned an unexpected response.", ex);
        }
    }

    private async Task<BillingException> ToExceptionAsync(HttpMethod method, string path, HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var status = (int)response.StatusCode;
        var errors = ReadErrors(await response.Content.ReadAsStringAsync(cancellationToken));
        _logger.LogWarning("Maxio {Method} {Path} returned {StatusCode}: {Errors}", method, path, status,
            string.Join("; ", errors));

        return response.StatusCode switch
        {
            HttpStatusCode.UnprocessableEntity => new BillingRejectedException(errors),
            HttpStatusCode.TooManyRequests => new BillingUnavailableException("The billing service is busy. Please try again."),
            _ when status >= 500 => new BillingUnavailableException("The billing service is temporarily unavailable. Please try again."),
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                new BillingProviderException("The billing service refused this server's credentials."),
            _ => new BillingProviderException("The billing service returned an unexpected response.")
        };
    }

    // The spec's error models put "errors" as a list of strings (Error-List-Response) or as an
    // object of field to message (Customer-Error).
    private static IReadOnlyList<string> ReadErrors(string body)
    {
        var messages = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("errors", out var errors))
            {
                switch (errors.ValueKind)
                {
                    case JsonValueKind.Array:
                        messages.AddRange(errors.EnumerateArray().Select(e => e.ToString()));
                        break;
                    case JsonValueKind.Object:
                        messages.AddRange(errors.EnumerateObject().Select(p => $"{p.Name}: {p.Value}"));
                        break;
                    case JsonValueKind.String:
                        messages.Add(errors.GetString()!);
                        break;
                }
            }
        }
        catch (JsonException)
        {
            // Not every error response has a JSON body.
        }

        return messages;
    }

    private void EnsureConfigured()
    {
        var missing = _options.MissingSettings();
        if (missing.Count > 0)
        {
            _logger.LogError("Subscription billing is not configured. Missing: {Settings}", string.Join(", ", missing));
            throw new BillingNotConfiguredException("Subscription billing is not configured on this server.");
        }
    }

    private static BillingProviderException UnexpectedResponse() =>
        new("The billing service returned an unexpected response.");

    private static SubscriptionPlan ToPlan(ProductModel product, string currency) => new(
        product.Handle!,
        product.Name ?? product.Handle!,
        product.Description,
        product.PriceInCents ?? 0,
        currency,
        product.Interval ?? 1,
        product.IntervalUnit ?? "month",
        product.InitialChargeInCents,
        product.TrialPriceInCents,
        product.TrialInterval,
        product.TrialIntervalUnit,
        product.RequireCreditCard ?? false);

    private static CustomerSubscription ToSubscription(SubscriptionModel subscription)
    {
        var state = subscription.State ?? "unknown";

        return new CustomerSubscription(
            subscription.Id,
            subscription.Reference,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0,
            subscription.Currency ?? string.Empty,
            subscription.Product?.Interval,
            subscription.Product?.IntervalUnit,
            state,
            // next_assessment_at is when payment is next attempted; it diverges from the period end during retries.
            SubscriptionStates.HasEnded(state) ? null : subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            subscription.CreatedAt,
            subscription.CancelAtEndOfPeriod ?? false);
    }
}

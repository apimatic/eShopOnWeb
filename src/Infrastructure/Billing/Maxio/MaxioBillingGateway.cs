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

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// <see cref="IBillingGateway"/> backed by the Maxio Advanced Billing REST API.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PageSize = 200;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _httpClient;
    private readonly MaxioSettings _settings;
    private readonly MaxioSiteCache _siteCache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient httpClient,
        IOptions<MaxioSettings> settings,
        MaxioSiteCache siteCache,
        ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _siteCache = siteCache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        EnsureConfigured();

        var family = Uri.EscapeDataString(_settings.ProductFamilyHandle!.Trim());
        var plans = new List<SubscriptionPlan>();

        for (var page = 1; ; page++)
        {
            var products = await GetOrDefaultAsync<List<MaxioProductEnvelope>>(
                $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}", "list plans", cancellationToken)
                ?? throw new BillingNotConfiguredException("The configured product family does not exist on the billing site.");

            plans.AddRange(products
                .Select(envelope => envelope.Product)
                .Where(product => product.ArchivedAt is null && !string.IsNullOrEmpty(product.Handle))
                .Select(ToPlan));

            if (products.Count < PageSize)
            {
                return plans;
            }
        }
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();

        var envelope = await GetOrDefaultAsync<MaxioCustomerEnvelope>(
            $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", "find customer", cancellationToken);

        return envelope is null ? null : ToCustomer(envelope.Customer, reference);
    }

    public async Task<BillingCustomer> CreateCustomerAsync(string reference, SubscriberProfile profile,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();

        var body = new MaxioCreateCustomerRequest(
            new MaxioNewCustomer(profile.FirstName, profile.LastName, profile.Email, reference));
        var envelope = await PostAsync<MaxioCustomerEnvelope>("customers.json", body, "create customer", cancellationToken);

        _logger.LogInformation("Created Maxio customer {CustomerId}", envelope.Customer.Id);
        return ToCustomer(envelope.Customer, reference);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();

        var envelopes = await GetOrDefaultAsync<List<MaxioSubscriptionEnvelope>>(
            $"customers/{customerId}/subscriptions.json", "list subscriptions", cancellationToken);

        return envelopes?.Select(e => ToSubscription(e.Subscription)).ToList() ?? new List<CustomerSubscription>();
    }

    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();

        // Signup collects no card, so Maxio must invoice rather than charge automatically.
        var collectionMethod = await GetInvoiceCollectionMethodAsync(cancellationToken);
        var body = new MaxioCreateSubscriptionRequest(
            new MaxioNewSubscription(planHandle, customerId, collectionMethod), idempotencyKey);
        var envelope = await PostAsync<MaxioSubscriptionEnvelope>("subscriptions.json", body, "create subscription", cancellationToken);

        _logger.LogInformation("Created Maxio subscription {SubscriptionId} for customer {CustomerId}",
            envelope.Subscription.Id, customerId);
        return ToSubscription(envelope.Subscription);
    }

    private async Task<string> GetInvoiceCollectionMethodAsync(CancellationToken cancellationToken)
    {
        if (_siteCache.InvoiceCollectionMethod is { } cached)
        {
            return cached;
        }

        var envelope = await GetOrDefaultAsync<MaxioSiteEnvelope>("site.json", "read site", cancellationToken)
            ?? throw new BillingUnavailableException("The billing site could not be read.");

        // Relationship Invoicing sites call it "remittance"; legacy Statements sites call it "invoice".
        return _siteCache.InvoiceCollectionMethod =
            envelope.Site.RelationshipInvoicingEnabled == false ? "invoice" : "remittance";
    }

    private void EnsureConfigured()
    {
        var missing = _settings.FindMissingSettings();
        if (missing.Count > 0)
        {
            _logger.LogError("Maxio billing is not configured. Missing: {MissingSettings}", string.Join(", ", missing));
            throw new BillingNotConfiguredException("Subscription billing is not configured.");
        }
    }

    /// <returns>Default when the resource does not exist.</returns>
    private async Task<T?> GetOrDefaultAsync<T>(string path, string operation, CancellationToken cancellationToken)
        where T : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await SendAsync(request, operation, cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, operation, isWrite: false, cancellationToken);
        return await ReadAsync<T>(response, operation, isWrite: false, cancellationToken);
    }

    private async Task<T> PostAsync<T>(string path, object body, string operation, CancellationToken cancellationToken)
        where T : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(body, body.GetType(), options: Json)
        };
        using var response = await SendAsync(request, operation, cancellationToken);

        await EnsureSuccessAsync(response, operation, isWrite: true, cancellationToken);
        return await ReadAsync<T>(response, operation, isWrite: true, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, string operation,
        CancellationToken cancellationToken)
    {
        var isWrite = request.Method != HttpMethod.Get;
        try
        {
            return await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Maxio {Operation} timed out", operation);
            throw new BillingUnavailableException("The billing system did not respond in time.", ex)
            {
                IsTimeout = true,
                OutcomeUnknown = isWrite
            };
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Maxio {Operation} could not be sent", operation);
            throw new BillingUnavailableException("The billing system could not be reached.", ex) { OutcomeUnknown = isWrite };
        }
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage response, string operation, bool isWrite,
        CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var status = (int)response.StatusCode;
        _logger.LogWarning("Maxio {Operation} failed with status {StatusCode}", operation, status);

        switch (response.StatusCode)
        {
            case HttpStatusCode.Conflict:
                throw new BillingDuplicateRequestException();

            case HttpStatusCode.UnprocessableEntity:
                var errors = ParseErrors(await response.Content.ReadAsStringAsync(cancellationToken));
                _logger.LogWarning("Maxio {Operation} was rejected: {Errors}", operation, string.Join(" ", errors));
                throw new BillingRejectedException(errors);

            case HttpStatusCode.TooManyRequests:
                throw new BillingUnavailableException("The billing system is busy. Please try again shortly.")
                {
                    IsThrottled = true,
                    RetryAfter = response.Headers.RetryAfter?.Delta
                };

            case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                _logger.LogError("Maxio refused the configured credentials. Check Maxio:ApiKey and the site address.");
                throw new BillingException("The billing system refused this application's credentials.");

            default:
                if (status >= 500)
                {
                    throw new BillingUnavailableException("The billing system returned an error.") { OutcomeUnknown = isWrite };
                }

                throw new BillingException("The billing system could not process the request.");
        }
    }

    private async Task<T> ReadAsync<T>(HttpResponseMessage response, string operation, bool isWrite,
        CancellationToken cancellationToken) where T : class
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken)
                ?? throw new JsonException("The response body was empty.");
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} returned an unreadable response", operation);
            throw new BillingUnavailableException("The billing system returned an unreadable response.", ex)
            {
                OutcomeUnknown = isWrite
            };
        }
    }

    /// <summary>Maxio reports errors as a list of messages, or as an object keyed by resource.</summary>
    private static IReadOnlyList<string> ParseErrors(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("errors", out var errors))
            {
                return errors.ValueKind switch
                {
                    JsonValueKind.Array => errors.EnumerateArray().Select(e => e.ToString()).ToList(),
                    JsonValueKind.Object => errors.EnumerateObject().Select(p => $"{p.Name}: {p.Value}").ToList(),
                    _ => new List<string> { errors.ToString() }
                };
            }
        }
        catch (JsonException)
        {
            // Fall through: an unparseable error body carries nothing safe to show.
        }

        return Array.Empty<string>();
    }

    private static SubscriptionPlan ToPlan(MaxioProduct product) => new()
    {
        Handle = product.Handle!,
        Name = product.Name ?? product.Handle!,
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit ?? string.Empty,
        InitialChargeInCents = product.InitialChargeInCents,
        TrialInterval = product.TrialInterval,
        TrialIntervalUnit = product.TrialInterval is null ? null : product.TrialIntervalUnit,
        RequiresPaymentMethod = product.RequireCreditCard ?? false
    };

    private static BillingCustomer ToCustomer(MaxioCustomer customer, string reference) =>
        new(customer.Id, customer.Reference ?? reference);

    private static CustomerSubscription ToSubscription(MaxioSubscription subscription)
    {
        var state = subscription.State ?? string.Empty;
        return new CustomerSubscription
        {
            Id = subscription.Id,
            State = state,
            PlanHandle = subscription.Product?.Handle ?? string.Empty,
            PlanName = subscription.Product?.Name ?? string.Empty,
            PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0,
            Currency = subscription.Currency ?? string.Empty,
            Interval = subscription.Product?.Interval ?? 0,
            IntervalUnit = subscription.Product?.IntervalUnit ?? string.Empty,
            NextBillingDate = SubscriptionStates.IsEnded(state)
                ? null
                : subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            CreatedAt = subscription.CreatedAt,
            CanceledAt = subscription.CanceledAt,
            CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false,
            PaymentCollectionMethod = subscription.PaymentCollectionMethod ?? string.Empty
        };
    }
}

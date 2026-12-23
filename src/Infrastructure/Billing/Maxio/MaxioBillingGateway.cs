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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Maxio Advanced Billing client, written against the OpenAPI specification in maxio-spec/.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PageSize = 200; // largest the API allows

    private readonly HttpClient _http;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioBillingGateway> logger)
    {
        _http = http;
        _options = options.Value;
        _logger = logger;
    }

    // operationId: listProductsForProductFamily
    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var family = Uri.EscapeDataString(_options.ProductFamilyHandle!.Trim());
        var plans = new List<SubscriptionPlan>();

        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{family}/products.json";
            var batch = await SendAsync<List<ProductResponse>>(HttpMethod.Get, path,
                $"?page={page}&per_page={PageSize}", body: null, cancellationToken);
            if (batch is null)
            {
                throw new BillingException(BillingFailure.Misconfigured,
                    $"Product family '{_options.ProductFamilyHandle}' was not found on the billing site.");
            }

            // A plan without a handle cannot be addressed by this API, so it is not offered.
            plans.AddRange(batch
                .Select(r => r.Product)
                .Where(p => p is { ArchivedAt: null } && !string.IsNullOrEmpty(p.Handle))
                .Select(p => ToPlan(p!)));

            if (batch.Count < PageSize) return plans;
        }
    }

    // operationId: readCustomerByReference
    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var response = await SendAsync<CustomerResponse>(HttpMethod.Get, "customers/lookup.json",
            $"?reference={Uri.EscapeDataString(reference)}", body: null, cancellationToken);

        return response is null ? null : ToCustomer(response);
    }

    // operationId: createCustomer
    public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var body = new CreateCustomerRequest(
            new CreateCustomer(customer.FirstName, customer.LastName, customer.Email, customer.Reference));

        var response = await SendAsync<CustomerResponse>(HttpMethod.Post, "customers.json", query: null, body, cancellationToken);

        return ToCustomer(response ?? throw NotFound("customers.json"));
    }

    // operationId: listCustomerSubscriptions
    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var path = $"customers/{customerId}/subscriptions.json";
        var response = await SendAsync<List<SubscriptionResponse>>(HttpMethod.Get, path, query: null, body: null, cancellationToken)
            ?? throw NotFound(path);

        return response.Select(r => ToSubscription(r.Subscription)).ToList();
    }

    // operationId: createSubscription
    public async Task<CustomerSubscription> CreateSubscriptionAsync(NewSubscription subscription,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var body = new CreateSubscriptionRequest(new CreateSubscription(
            subscription.PlanHandle,
            subscription.CustomerId,
            subscription.Reference,
            await InvoiceCollectionMethodAsync(cancellationToken)));

        var response = await SendAsync<SubscriptionResponse>(HttpMethod.Post, "subscriptions.json", query: null, body, cancellationToken)
            ?? throw NotFound("subscriptions.json");

        return ToSubscription(response.Subscription);
    }

    /// <summary>
    /// No card is captured here, so subscriptions are billed by invoice. The default
    /// ("automatic") is refused for a priced plan without a payment profile. The name of the
    /// invoice method depends on the site: "remittance" under Relationship Invoicing,
    /// "invoice" under the legacy Statements architecture.
    /// </summary>
    private async Task<string> InvoiceCollectionMethodAsync(CancellationToken cancellationToken)
    {
        try
        {
            // operationId: readSite
            var response = await SendAsync<SiteResponse>(HttpMethod.Get, "site.json", query: null, body: null, cancellationToken);
            return response?.Site?.RelationshipInvoicingEnabled == false ? "invoice" : "remittance";
        }
        catch (BillingException ex)
        {
            _logger.LogWarning(ex, "Could not read the billing site settings; assuming Relationship Invoicing.");
            return "remittance";
        }
    }

    /// <summary>Returns null for 404. Every other unsuccessful outcome throws.</summary>
    private async Task<T?> SendAsync<T>(HttpMethod method, string path, string? query, object? body,
        CancellationToken cancellationToken) where T : class
    {
        using var request = new HttpRequestMessage(method, new Uri(_options.ResolveBaseAddress()!, path + query));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey!.Trim()}:x")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType());
        }

        // Log the path only: query strings carry customer references.
        var stopwatch = Stopwatch.StartNew();
        try
        {
            using var response = await _http.SendAsync(request, cancellationToken);
            _logger.LogInformation("Maxio {Method} {Path} returned {StatusCode} in {Elapsed} ms.",
                method, path, (int)response.StatusCode, stopwatch.ElapsedMilliseconds);

            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode) throw await ToExceptionAsync(response, cancellationToken);

            return await response.Content.ReadFromJsonAsync<T>(cancellationToken: cancellationToken)
                ?? throw Unexpected("an empty body");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "Maxio {Method} {Path} could not be sent.", method, path);
            throw new BillingException(BillingFailure.Unavailable, "The billing system could not be reached.", innerException: ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Maxio {Method} {Path} timed out.", method, path);
            throw new BillingException(BillingFailure.Unavailable, "The billing system did not answer in time.", innerException: ex);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Maxio {Method} {Path} returned a body that could not be read.", method, path);
            throw new BillingException(BillingFailure.Unavailable, "The billing system sent an unreadable response.", innerException: ex);
        }
    }

    private async Task<BillingException> ToExceptionAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var status = (int)response.StatusCode;
        switch (response.StatusCode)
        {
            case HttpStatusCode.Unauthorized:
            case HttpStatusCode.Forbidden:
                return new BillingException(BillingFailure.Misconfigured,
                    $"The billing system refused the configured credentials (HTTP {status}).");

            case HttpStatusCode.UnprocessableEntity:
                var errors = ReadErrors(await response.Content.ReadAsStringAsync(cancellationToken));
                _logger.LogWarning("Maxio rejected the request: {Errors}", string.Join(" ", errors));
                return new BillingException(BillingFailure.Rejected, "The billing system rejected the request.", errors);

            case HttpStatusCode.TooManyRequests:
                return new BillingException(BillingFailure.RateLimited, "The billing system is rate limiting requests.",
                    retryAfter: response.Headers.RetryAfter?.Delta);

            default:
                return new BillingException(BillingFailure.Unavailable, $"The billing system answered HTTP {status}.");
        }
    }

    /// <summary>
    /// The specification describes several error shapes: <c>{"errors":[..]}</c>,
    /// <c>{"errors":{"customer":".."}}</c> and <c>{"error":".."}</c>.
    /// </summary>
    private static IReadOnlyList<string> ReadErrors(string body)
    {
        var errors = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (property.NameEquals("errors") || property.NameEquals("error"))
                    {
                        Collect(property.Value, prefix: null, errors);
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON: there is nothing safe to pass on.
        }
        return errors;

        static void Collect(JsonElement element, string? prefix, List<string> into)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    into.Add(prefix is null ? element.GetString()! : $"{prefix}: {element.GetString()}");
                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray()) Collect(item, prefix, into);
                    break;
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject()) Collect(property.Value, property.Name, into);
                    break;
            }
        }
    }

    private void EnsureConfigured()
    {
        var missing = _options.MissingSettings();
        if (missing.Length > 0)
        {
            throw new BillingException(BillingFailure.Misconfigured,
                $"Subscription billing is not configured. Missing: {string.Join(", ", missing)}.");
        }

        if (_options.ResolveBaseAddress() is null)
        {
            throw new BillingException(BillingFailure.Misconfigured,
                "Subscription billing is not configured. Maxio:BaseUrl or Maxio:Subdomain does not form a valid address.");
        }
    }

    private static SubscriptionPlan ToPlan(Product product) => new(
        product.Handle!,
        product.Name ?? product.Handle!,
        product.Description,
        product.PriceInCents ?? throw Unexpected("a product without a price"),
        product.Interval ?? throw Unexpected("a product without a billing interval"),
        product.IntervalUnit ?? throw Unexpected("a product without a billing interval unit"),
        product.RequireCreditCard ?? false,
        product.InitialChargeInCents,
        product.TrialPriceInCents,
        product.TrialInterval,
        product.TrialIntervalUnit);

    private static BillingCustomer ToCustomer(CustomerResponse response) => response.Customer is { Id: > 0 } customer
        ? new BillingCustomer(customer.Id, customer.Reference ?? string.Empty)
        : throw Unexpected("a customer without an id");

    private static CustomerSubscription ToSubscription(Subscription? subscription)
    {
        if (subscription is not { Id: > 0, State: not null })
        {
            throw Unexpected("a subscription without an id and state");
        }

        var result = new CustomerSubscription(
            subscription.Id,
            subscription.Reference,
            subscription.State,
            subscription.Product?.Handle,
            subscription.Product?.Name,
            subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0,
            subscription.Currency,
            subscription.Product?.Interval,
            subscription.Product?.IntervalUnit,
            NextBillingAt: null,
            subscription.CurrentPeriodEndsAt,
            subscription.CreatedAt,
            subscription.CancelAtEndOfPeriod ?? false);

        // Nothing more will be billed once a subscription has ended or is set to end.
        return result.IsLive && !result.CancelAtEndOfPeriod
            ? result with { NextBillingAt = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt }
            : result;
    }

    private static BillingException Unexpected(string what) =>
        new(BillingFailure.Unavailable, $"The billing system sent {what}.");

    private static BillingException NotFound(string path) =>
        new(BillingFailure.Unavailable, $"The billing system answered HTTP 404 for {path}.");
}

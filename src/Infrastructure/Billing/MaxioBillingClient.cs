using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// <see cref="ISubscriptionBillingClient"/> implementation backed by the Maxio
/// Advanced Billing REST API (Chargify-compatible).
/// </summary>
/// <remarks>
/// Endpoint contract verified against the live Maxio sandbox and the official
/// maxio-com Advanced Billing SDK documentation:
/// <list type="bullet">
/// <item><description>GET  /product_families.json — list product families (paged)</description></item>
/// <item><description>GET  /product_families/{id}/products.json — list plans of a family (paged)</description></item>
/// <item><description>GET  /customers/lookup.json?reference=… — read customer by reference (404 when absent)</description></item>
/// <item><description>POST /customers.json — create customer (reference must be unique)</description></item>
/// <item><description>GET  /customers/{id}/subscriptions.json — list a customer's subscriptions (paged)</description></item>
/// <item><description>GET  /subscriptions/lookup.json?reference=… — read subscription by reference (404 when absent)</description></item>
/// <item><description>POST /subscriptions.json — create subscription (reference must be unique)</description></item>
/// </list>
/// </remarks>
public class MaxioBillingClient : ISubscriptionBillingClient
{
    private const int PageSize = 100;
    private const int MaxPages = 100;

    private readonly HttpClient _httpClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingClient> _logger;

    public MaxioBillingClient(HttpClient httpClient, IOptions<MaxioOptions> options, ILogger<MaxioBillingClient> logger)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<BillingPlanInfo>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var familyHandle = RequireProductFamilyHandle();
        var family = await FindProductFamilyAsync(familyHandle, cancellationToken);
        if (family is null)
        {
            throw new BillingConfigurationException(
                $"Maxio product family with handle '{familyHandle}' was not found on the configured Maxio site.");
        }

        var products = new List<MaxioProduct>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var element = await SendAsync(HttpMethod.Get,
                $"product_families/{family.Id}/products.json?per_page={PageSize}&page={page}",
                body: null, cancellationToken);
            var batch = MaxioJson.ReadList<MaxioProduct>(element);
            products.AddRange(batch);
            if (batch.Count < PageSize)
            {
                break;
            }
        }

        return products
            .Where(p => p.ArchivedAt is null && !string.IsNullOrWhiteSpace(p.Handle))
            .Select(p => new BillingPlanInfo(
                Id: p.Id,
                Handle: p.Handle!,
                Name: p.Name ?? p.Handle!,
                Description: p.Description,
                PriceInCents: p.PriceInCents,
                Interval: p.Interval,
                IntervalUnit: p.IntervalUnit ?? "month",
                ProductFamilyHandle: p.ProductFamily?.Handle ?? family.Handle))
            .ToList();
    }

    /// <inheritdoc />
    public async Task<BillingCustomerInfo?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);

        try
        {
            var element = await SendAsync(HttpMethod.Get,
                $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
                body: null, cancellationToken);
            var customer = MaxioJson.ReadObject<MaxioCustomer>(element);
            return customer is null ? null : Map(customer);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<BillingCustomerInfo> EnsureCustomerAsync(BillingCustomerSeed customer, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(customer);
        ArgumentException.ThrowIfNullOrWhiteSpace(customer.Reference);

        var existing = await FindCustomerAsync(customer.Reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            var element = await SendAsync(HttpMethod.Post, "customers.json",
                new MaxioCreateCustomerBody
                {
                    Customer = new MaxioCustomerRequest
                    {
                        Reference = customer.Reference,
                        Email = customer.Email,
                        FirstName = customer.FirstName,
                        LastName = customer.LastName,
                        Organization = customer.Organization,
                    }
                }, cancellationToken);

            var created = MaxioJson.ReadObject<MaxioCustomer>(element)
                ?? throw new MaxioApiException(HttpStatusCode.OK, new[] { "Maxio returned an empty customer response." }, "customers.json");

            _logger.LogInformation("Created Maxio customer {CustomerId} for reference {Reference}.", created.Id, created.Reference);
            return Map(created);
        }
        catch (MaxioApiException ex) when (ex.IsDuplicateReference)
        {
            // Lost a race: another request created the customer for this reference first.
            _logger.LogWarning(ex, "Maxio customer reference {Reference} already exists; loading the existing customer.", customer.Reference);
            return await FindCustomerAsync(customer.Reference, cancellationToken)
                ?? throw new MaxioApiException(ex.StatusCode, ex.Errors, ex.RequestPath);
        }
    }

    /// <inheritdoc />
    public async Task<BillingSubscriptionInfo?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);

        try
        {
            var element = await SendAsync(HttpMethod.Get,
                $"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}",
                body: null, cancellationToken);
            var subscription = MaxioJson.ReadObject<MaxioSubscription>(element);
            return subscription is null ? null : Map(subscription);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<BillingSubscriptionInfo>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var subscriptions = new List<MaxioSubscription>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var element = await SendAsync(HttpMethod.Get,
                $"customers/{customerId}/subscriptions.json?per_page={PageSize}&page={page}",
                body: null, cancellationToken);
            var batch = MaxioJson.ReadList<MaxioSubscription>(element);
            subscriptions.AddRange(batch);
            if (batch.Count < PageSize)
            {
                break;
            }
        }

        return subscriptions.Select(Map).ToList();
    }

    /// <inheritdoc />
    public async Task<BillingSubscriptionInfo> CreateSubscriptionAsync(BillingSubscriptionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.CustomerReference);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.PlanHandle);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SubscriptionReference);

        try
        {
            var element = await SendAsync(HttpMethod.Post, "subscriptions.json",
                new MaxioCreateSubscriptionBody
                {
                    Subscription = new MaxioSubscriptionRequest
                    {
                        ProductHandle = request.PlanHandle,
                        CustomerReference = request.CustomerReference,
                        Reference = request.SubscriptionReference,
                        PaymentCollectionMethod = _options.PaymentCollectionMethod,
                    }
                }, cancellationToken);

            var created = MaxioJson.ReadObject<MaxioSubscription>(element)
                ?? throw new MaxioApiException(HttpStatusCode.OK, new[] { "Maxio returned an empty subscription response." }, "subscriptions.json");

            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} (state {State}) for customer reference {CustomerReference} on plan {PlanHandle}.",
                created.Id, created.State, request.CustomerReference, request.PlanHandle);
            return Map(created);
        }
        catch (MaxioApiException ex) when (ex.IsDuplicateReference)
        {
            // Lost a race: a subscription with this reference already exists. Surface it
            // so callers converge on a single subscription (idempotent create).
            _logger.LogWarning(ex, "Maxio subscription reference {Reference} already exists; loading the existing subscription.",
                request.SubscriptionReference);
            return await FindSubscriptionAsync(request.SubscriptionReference, cancellationToken)
                ?? throw new MaxioApiException(ex.StatusCode, ex.Errors, ex.RequestPath);
        }
    }

    private async Task<MaxioProductFamily?> FindProductFamilyAsync(string handle, CancellationToken cancellationToken)
    {
        for (var page = 1; page <= MaxPages; page++)
        {
            var element = await SendAsync(HttpMethod.Get,
                $"product_families.json?per_page={PageSize}&page={page}",
                body: null, cancellationToken);
            var batch = MaxioJson.ReadList<MaxioProductFamily>(element);
            var match = batch.FirstOrDefault(f =>
                string.Equals(f.Handle, handle, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match;
            }

            if (batch.Count < PageSize)
            {
                return null;
            }
        }

        return null;
    }

    private async Task<JsonElement> SendAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        var apiKey = _options.ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new BillingConfigurationException(
                $"{MaxioOptions.SectionName}:ApiKey is not configured. Provide the Maxio API key via user secrets or environment variables.");
        }

        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body, body.GetType(), MaxioJson.Options);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var payload = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new MaxioApiException(response.StatusCode, MaxioJson.ReadErrors(payload), path);
        }

        if (string.IsNullOrWhiteSpace(payload))
        {
            return JsonDocument.Parse("{}").RootElement;
        }

        using var document = JsonDocument.Parse(payload);
        return document.RootElement.Clone();
    }

    private string RequireProductFamilyHandle()
    {
        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new BillingConfigurationException(
                $"{MaxioOptions.SectionName}:ProductFamilyHandle is not configured. Provide the product family handle via user secrets or environment variables.");
        }

        return _options.ProductFamilyHandle.Trim();
    }

    private static BillingCustomerInfo Map(MaxioCustomer customer) => new(
        Id: customer.Id,
        Reference: customer.Reference,
        Email: customer.Email ?? string.Empty,
        FirstName: customer.FirstName,
        LastName: customer.LastName,
        Organization: customer.Organization);

    private static BillingSubscriptionInfo Map(MaxioSubscription subscription)
    {
        var product = subscription.Product;
        return new BillingSubscriptionInfo(
            Id: subscription.Id,
            State: subscription.State,
            Reference: subscription.Reference,
            PlanHandle: product?.Handle,
            PlanName: product?.Name,
            PlanPriceInCents: subscription.ProductPriceInCents ?? product?.PriceInCents,
            PlanInterval: product?.Interval,
            PlanIntervalUnit: product?.IntervalUnit,
            CurrentPeriodStartedAt: subscription.CurrentPeriodStartedAt,
            CurrentPeriodEndsAt: subscription.CurrentPeriodEndsAt,
            ActivatedAt: subscription.ActivatedAt,
            CreatedAt: subscription.CreatedAt,
            CanceledAt: subscription.CanceledAt,
            CancelAtEndOfPeriod: subscription.CancelAtEndOfPeriod,
            PaymentCollectionMethod: subscription.PaymentCollectionMethod);
    }
}
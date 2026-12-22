using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Orchestrates the eShopOnWeb ⇄ Maxio subscription flow.
///
/// Identity mapping: an eShopOnWeb user (identified by their username, which the JWT carries)
/// maps to a Maxio customer whose <c>reference</c> is "eshop-{username}". Maxio enforces
/// uniqueness of <c>reference</c>, and customers/subscriptions are looked up by it before being
/// created, so a double-click can never produce two customers or two subscriptions.
///
/// Maxio is the billing system of record — no local persistence is required (or performed),
/// which also keeps the integration correct when the app runs on an ephemeral database.
/// </summary>
public class SubscriptionService
{
    /// <summary>Prefix that namespaces eShopOnWeb customers on a Maxio site.</summary>
    public const string CustomerReferencePrefix = "eshop-";

    /// <summary>
    /// Preferred default plan handle when the caller does not name one. Falls back to the
    /// lowest-priced plan of the configured family on catalogs that do not have it, so the
    /// same build works against a different catalog.
    /// </summary>
    public const string DefaultPlanHandle = "eshop-pro";

    private static readonly string[] s_terminalStates = { "canceled", "expired" };

    private readonly IMaxioClient _maxioClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(IMaxioClient maxioClient, IOptions<MaxioOptions> options, ILogger<SubscriptionService> logger)
    {
        _maxioClient = maxioClient;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>Lists the subscribable plans of the configured product family.</summary>
    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var products = await GetAvailableProductsAsync(cancellationToken);

        return products
            .OrderBy(p => p.PriceInCents)
            .ThenBy(p => p.Handle, StringComparer.OrdinalIgnoreCase)
            .Select(MapToPlanDto)
            .ToList();
    }

    /// <summary>
    /// Subscribes the user to a plan. Idempotent: when the user already holds a live subscription
    /// to the same plan, that subscription is returned instead of creating a duplicate.
    /// </summary>
    public async Task<SubscriptionDto> SubscribeAsync(string username, string? planHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            throw new ArgumentException("A username is required to subscribe.", nameof(username));
        }

        // Resolve the plan first so an invalid request fails before any customer is created.
        var plan = await ResolvePlanAsync(planHandle, cancellationToken);
        var customer = await EnsureCustomerAsync(username, cancellationToken);

        // Fast path: the user already has a live subscription to this plan (covers re-submits
        // after the response was lost, and the common double-click case).
        var existingSubscriptions = await _maxioClient.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        var liveSubscription = existingSubscriptions.FirstOrDefault(s =>
            string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase) &&
            !IsTerminalState(s.State));

        if (liveSubscription != null)
        {
            _logger.LogInformation(
                "User {Username} already has subscription {SubscriptionId} for plan {PlanHandle}; returning it.",
                username, liveSubscription.Id, plan.Handle);
            return MapToSubscriptionDto(liveSubscription);
        }

        // Deterministic reference: Maxio rejects duplicate references, which makes concurrent
        // attempts converge on a single subscription. If the reference is taken by a terminal
        // (canceled/expired) subscription, re-subscribe with a reference derived from it.
        var baseReference = BuildSubscriptionReference(username, plan.Handle!);
        var existingByReference = await _maxioClient.FindSubscriptionByReferenceAsync(baseReference, cancellationToken);

        var reference = baseReference;
        if (existingByReference != null && IsTerminalState(existingByReference.State))
        {
            reference = $"{baseReference}-resub-{existingByReference.Id}";
        }

        var subscription = await _maxioClient.CreateSubscriptionAsync(
            customerReference: customer.Reference ?? BuildCustomerReference(username),
            productHandle: plan.Handle!,
            reference: reference,
            cancellationToken: cancellationToken);

        _logger.LogInformation(
            "Subscribed user {Username} to plan {PlanHandle} (subscription {SubscriptionId}, state {State}).",
            username, plan.Handle, subscription.Id, subscription.State);

        return MapToSubscriptionDto(subscription);
    }

    /// <summary>Lists every subscription belonging to the user's Maxio customer (empty when they have never subscribed).</summary>
    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string username, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            throw new ArgumentException("A username is required to list subscriptions.", nameof(username));
        }

        var customer = await _maxioClient.FindCustomerByReferenceAsync(BuildCustomerReference(username), cancellationToken);
        if (customer == null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await _maxioClient.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);

        return subscriptions
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .Select(MapToSubscriptionDto)
            .ToList();
    }

    /// <summary>
    /// Ensures a Maxio customer exists for the eShopOnWeb user, keyed by the unique
    /// "eshop-{username}" reference. Idempotent and race-safe: a create that loses the race
    /// with a duplicate-reference 422 resolves to the customer the winner created.
    /// </summary>
    public async Task<MaxioCustomerModel> EnsureCustomerAsync(string username, CancellationToken cancellationToken = default)
    {
        var reference = BuildCustomerReference(username);

        var existing = await _maxioClient.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (existing != null)
        {
            return existing;
        }

        // eShopOnWeb usernames are e-mail addresses in this app; use them as the customer name
        // and contact e-mail so the Maxio record is meaningful on its own.
        var customer = await _maxioClient.CreateCustomerAsync(
            firstName: username,
            lastName: "eShopOnWeb",
            email: username,
            reference: reference,
            cancellationToken: cancellationToken);

        _logger.LogInformation("Created Maxio customer {CustomerId} (reference {Reference}) for user {Username}.",
            customer.Id, reference, username);

        return customer;
    }

    public static string BuildCustomerReference(string username) => $"{CustomerReferencePrefix}{username}";

    private static string BuildSubscriptionReference(string username, string planHandle) =>
        $"{CustomerReferencePrefix}{username}-{planHandle}";

    private async Task<MaxioProductFamilyModel> ResolveProductFamilyAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new MaxioConfigurationException(
                "Maxio is not configured. Set 'Maxio:ProductFamilyHandle' via user-secrets or the MAXIO_DEFAULT_PRODUCT_FAMILY environment variable.");
        }

        var family = await _maxioClient.FindProductFamilyByHandleAsync(_options.ProductFamilyHandle!, cancellationToken);
        if (family == null)
        {
            throw new MaxioConfigurationException(
                $"Maxio product family '{_options.ProductFamilyHandle}' was not found on the configured site.");
        }

        return family;
    }

    private async Task<IReadOnlyList<MaxioProductModel>> GetAvailableProductsAsync(CancellationToken cancellationToken)
    {
        var family = await ResolveProductFamilyAsync(cancellationToken);
        var products = await _maxioClient.GetFamilyProductsAsync(family.Id, cancellationToken);

        return products
            .Where(p => p.ArchivedAt == null && !string.IsNullOrWhiteSpace(p.Handle))
            .ToList();
    }

    private async Task<MaxioProductModel> ResolvePlanAsync(string? planHandle, CancellationToken cancellationToken)
    {
        var products = await GetAvailableProductsAsync(cancellationToken);

        if (!string.IsNullOrWhiteSpace(planHandle))
        {
            var requested = products.FirstOrDefault(p =>
                string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase));

            if (requested == null)
            {
                throw new MaxioConfigurationException(
                    $"Plan '{planHandle}' is not available in product family '{_options.ProductFamilyHandle}'.");
            }

            return requested;
        }

        var ordered = products
            .OrderBy(p => p.PriceInCents)
            .ThenBy(p => p.Handle, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return ordered.FirstOrDefault(p =>
                string.Equals(p.Handle, DefaultPlanHandle, StringComparison.OrdinalIgnoreCase))
            ?? ordered.FirstOrDefault()
            ?? throw new MaxioConfigurationException(
                $"Product family '{_options.ProductFamilyHandle}' does not contain any subscribable plans.");
    }

    private static bool IsTerminalState(string? state) =>
        !string.IsNullOrEmpty(state) &&
        s_terminalStates.Any(t => string.Equals(state, t, StringComparison.OrdinalIgnoreCase));

    private static SubscriptionPlanDto MapToPlanDto(MaxioProductModel product) => new()
    {
        Handle = product.Handle,
        Name = product.Name,
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        Price = product.PriceInCents / 100m,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit,
        Taxable = product.Taxable,
    };

    internal static SubscriptionDto MapToSubscriptionDto(MaxioSubscriptionModel subscription) => new()
    {
        SubscriptionId = subscription.Id,
        Reference = subscription.Reference,
        State = subscription.State,
        PlanHandle = subscription.Product?.Handle,
        PlanName = subscription.Product?.Name,
        PriceInCents = subscription.ProductPriceInCents,
        Price = subscription.ProductPriceInCents / 100m,
        Interval = subscription.Product?.Interval ?? 0,
        IntervalUnit = subscription.Product?.IntervalUnit,
        NextBillingDate = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
        CurrentPeriodStartsAt = subscription.CurrentPeriodStartedAt,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        ActivatedAt = subscription.ActivatedAt,
        CreatedAt = subscription.CreatedAt,
        PaymentCollectionMethod = subscription.PaymentCollectionMethod,
        BalanceInCents = subscription.BalanceInCents,
    };
}
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using Microsoft.eShopWeb.Infrastructure.Maxio.Models;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Recurring-subscription billing on top of Maxio Advanced Billing.
///
/// Identity model: every eShopOnWeb user maps to exactly one Maxio customer via
/// a deterministic, unique <c>reference</c> derived from the user's name
/// ("eshop-&lt;sanitized-username&gt;"). Customers are looked up before being
/// created, and a create that loses a uniqueness race (422) falls back to a
/// re-lookup, so a double-click never produces two customers.
///
/// Subscription idempotency: a subscribe call first looks for an existing live
/// subscription to the requested plan and returns it instead of creating a new
/// one; the per-user semaphore serializes concurrent subscribes for the same
/// user within the process. Subscriptions carry their own deterministic
/// reference ("&lt;customer-reference&gt;-&lt;plan-handle&gt;") for traceability.
/// </summary>
public sealed class MaxioBillingService : ISubscriptionBillingService
{
    /// <summary>
    /// Spec end-of-life states (components/schemas/Subscription-State.yaml).
    /// Subscriptions in any other state still count as a live enrollment and
    /// block a duplicate subscribe.
    /// </summary>
    internal static readonly string[] TerminalStates =
    {
        "canceled",
        "expired",
        "failed_to_create",
        "trial_ended"
    };

    /// <summary>How many "-N" suffixes to try when a deterministic subscription reference is taken.</summary>
    private const int MaxReferenceSuffixAttempts = 10;

    /// <summary>
    /// Collection method used when enrolling users. The eShopOnWeb demo plans are
    /// seeded without a payment method (no card capture, no 3-DS), and a Maxio
    /// site configured for <c>automatic</c> collection rejects a cardless signup
    /// that carries an immediate balance (422 "No payment method was on file").
    /// <c>remittance</c> — the spec's own cardless create-subscription example —
    /// accepts the enrollment: the subscription goes active immediately and the
    /// balance is collected outside the platform. A site with cards on file and
    /// automatic collection would use <c>automatic</c> instead.
    /// </summary>
    internal const string CollectionMethod = "remittance";

    private readonly IMaxioGateway _gateway;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioBillingService> _logger;

    /// <summary>Serializes subscribe calls per user so concurrent double-clicks cannot race past the check-then-create.</summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _userLocks = new(StringComparer.OrdinalIgnoreCase);

    public MaxioBillingService(IMaxioGateway gateway, MaxioOptions options, ILogger<MaxioBillingService> logger)
    {
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SubscriptionPlanInfo>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        EnsureProductFamilyConfigured();

        var familyHandle = _options.ProductFamilyHandle!;
        var products = await _gateway.ListProductsAsync(cancellationToken);

        return products
            .Where(product => product.ArchivedAt is null)
            .Where(product => string.Equals(product.ProductFamily?.Handle, familyHandle, StringComparison.OrdinalIgnoreCase))
            .OrderBy(product => product.PriceInCents)
            .ThenBy(product => product.Name, StringComparer.Ordinal)
            .Select(MapPlan)
            .ToList();
    }

    /// <inheritdoc />
    public async Task<UserSubscriptionResult> SubscribeAsync(string userName, string productHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("User name must not be empty.", nameof(userName));
        }

        if (string.IsNullOrWhiteSpace(productHandle))
        {
            throw new ArgumentException("Product handle must not be empty.", nameof(productHandle));
        }

        var plans = await GetPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(candidate =>
            string.Equals(candidate.Handle, productHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new SubscriptionPlanNotFoundException(productHandle);

        // Serialize concurrent subscribes for the same user: a double-click cannot
        // slip a second check-then-create past the first one.
        var userLock = _userLocks.GetOrAdd(userName, _ => new SemaphoreSlim(1, 1));
        await userLock.WaitAsync(cancellationToken);
        try
        {
            var customer = await EnsureCustomerAsync(userName, cancellationToken);

            var existing = (await _gateway.ListSubscriptionsAsync(RequireId(customer), cancellationToken))
                .FirstOrDefault(subscription =>
                    string.Equals(subscription.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase) &&
                    !IsTerminalState(subscription.State));

            if (existing is not null)
            {
                _logger.LogInformation(
                    "User {UserName} already has a live subscription ({State}) to plan '{Handle}'; returning the existing subscription.",
                    userName, existing.State, plan.Handle);
                return new UserSubscriptionResult(MapSubscription(existing), WasCreated: false);
            }

            var reference = await BuildSubscriptionReferenceAsync(customer.Reference!, plan.Handle, cancellationToken);
            _logger.LogInformation(
                "Enrolling user {UserName} (Maxio customer {CustomerId}) in plan '{Handle}' with subscription reference '{Reference}'.",
                userName, customer.Id, plan.Handle, reference);

            var created = await _gateway.CreateSubscriptionAsync(new MaxioSubscription
            {
                ProductHandle = plan.Handle,
                CustomerId = customer.Id,
                Reference = reference,
                PaymentCollectionMethod = CollectionMethod
            }, cancellationToken);

            return new UserSubscriptionResult(MapSubscription(created), WasCreated: true);
        }
        finally
        {
            userLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<UserSubscriptionInfo>> GetSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("User name must not be empty.", nameof(userName));
        }

        var customer = await _gateway.GetCustomerByReferenceAsync(MaxioReferences.BuildCustomerReference(userName), cancellationToken);
        if (customer is null)
        {
            // The user has never subscribed — no billing customer exists yet.
            return Array.Empty<UserSubscriptionInfo>();
        }

        var subscriptions = await _gateway.ListSubscriptionsAsync(RequireId(customer), cancellationToken);
        return subscriptions
            .OrderByDescending(subscription => subscription.CreatedAt ?? DateTimeOffset.MinValue)
            .Select(MapSubscription)
            .ToList();
    }

    // --- Customer idempotency -------------------------------------------------

    /// <summary>
    /// Looks the user's Maxio customer up by deterministic reference and creates
    /// it when missing. A 422 from create means another concurrent request won
    /// the uniqueness race, so the customer is re-read instead of failing.
    /// </summary>
    private async Task<MaxioCustomer> EnsureCustomerAsync(string userName, CancellationToken cancellationToken)
    {
        var reference = MaxioReferences.BuildCustomerReference(userName);

        var existing = await _gateway.GetCustomerByReferenceAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var (firstName, lastName) = SplitUserName(userName);
        try
        {
            return await _gateway.CreateCustomerAsync(new MaxioCustomer
            {
                Reference = reference,
                FirstName = firstName,
                LastName = lastName,
                Email = userName,
                Organization = "eShopOnWeb"
            }, cancellationToken);
        }
        catch (MaxioApiException exception) when (exception.StatusCode == 422)
        {
            var raced = await _gateway.GetCustomerByReferenceAsync(reference, cancellationToken);
            if (raced is not null)
            {
                _logger.LogInformation(
                    "Customer reference '{Reference}' was created concurrently; reusing it.", reference);
                return raced;
            }

            throw;
        }
    }

    // --- Subscription reference ------------------------------------------------

    /// <summary>
    /// Builds a deterministic, free subscription reference:
    /// "&lt;customer-reference&gt;-&lt;plan-handle&gt;", suffixed with "-2", "-3", ...
    /// when an earlier (ended) subscription already occupies it.
    /// </summary>
    private async Task<string> BuildSubscriptionReferenceAsync(string customerReference, string planHandle, CancellationToken cancellationToken)
    {
        var baseReference = $"{customerReference}-{MaxioReferences.SanitizeReference(planHandle)}";

        if (await _gateway.FindSubscriptionByReferenceAsync(baseReference, cancellationToken) is null)
        {
            return baseReference;
        }

        for (var suffix = 2; suffix <= MaxReferenceSuffixAttempts; suffix++)
        {
            var candidate = $"{baseReference}-{suffix}";
            if (await _gateway.FindSubscriptionByReferenceAsync(candidate, cancellationToken) is null)
            {
                return candidate;
            }
        }

        // Practically unreachable: fall back to a guaranteed-free reference.
        return $"{baseReference}-{Guid.NewGuid():N}";
    }

    // --- Mapping helpers ---------------------------------------------------------

    /// <summary>
    /// Maxio always assigns a customer id on responses; the wire model keeps it
    /// nullable only so create requests can omit it.
    /// </summary>
    private static long RequireId(MaxioCustomer customer) =>
        customer.Id ?? throw new InvalidOperationException("Maxio returned a customer without an id.");

    private static bool IsTerminalState(string? state) =>
        state is not null && TerminalStates.Contains(state, StringComparer.OrdinalIgnoreCase);

    private static SubscriptionPlanInfo MapPlan(MaxioProduct product) => new(
        Id: product.Id,
        Handle: product.Handle ?? string.Empty,
        Name: product.Name ?? product.Handle ?? string.Empty,
        Description: product.Description,
        PriceInCents: product.PriceInCents,
        Interval: product.Interval,
        IntervalUnit: product.IntervalUnit ?? string.Empty,
        TrialPriceInCents: product.TrialPriceInCents,
        TrialInterval: product.TrialInterval,
        TrialIntervalUnit: product.TrialIntervalUnit,
        InitialChargeInCents: product.InitialChargeInCents,
        Taxable: product.Taxable,
        RequireCreditCard: product.RequireCreditCard,
        FamilyHandle: product.ProductFamily?.Handle,
        FamilyName: product.ProductFamily?.Name);

    private static UserSubscriptionInfo MapSubscription(MaxioSubscription subscription) => new(
        // Maxio always assigns an id on responses; the null-coalescing only
        // covers the wire model being nullable for create-request serialization.
        Id: subscription.Id ?? 0,
        State: subscription.State ?? "unknown",
        Reference: subscription.Reference,
        CustomerId: subscription.Customer?.Id,
        PlanHandle: subscription.Product?.Handle,
        PlanName: subscription.Product?.Name,
        PriceInCents: subscription.ProductPriceInCents,
        Interval: subscription.Product?.Interval,
        IntervalUnit: subscription.Product?.IntervalUnit,
        NextBillingDate: subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndedAt,
        CurrentPeriodStartedAt: subscription.CurrentPeriodStartedAt,
        CurrentPeriodEndedAt: subscription.CurrentPeriodEndedAt,
        CreatedAt: subscription.CreatedAt,
        ActivatedAt: subscription.ActivatedAt,
        CanceledAt: subscription.CanceledAt,
        TrialStartedAt: subscription.TrialStartedAt,
        TrialEndedAt: subscription.TrialEndedAt);

    // --- Reference helpers -------------------------------------------------------

    /// <summary>
    /// Splits the account name (an email address such as demouser@microsoft.com)
    /// into Maxio customer first/last name parts. Maxio requires both.
    /// </summary>
    private static (string FirstName, string LastName) SplitUserName(string userName)
    {
        var parts = userName.Split('@', 2);
        if (parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[0]) && !string.IsNullOrWhiteSpace(parts[1]))
        {
            return (MaxioReferences.SanitizeReference(parts[0]), MaxioReferences.SanitizeReference(parts[1].Split('.')[0]));
        }

        return (MaxioReferences.SanitizeReference(userName), "user");
    }

    private void EnsureProductFamilyConfigured()
    {
        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new MaxioNotConfiguredException(
                "Maxio:ProductFamilyHandle is not configured; cannot determine which plans are subscribable. " +
                "Set it via appsettings.json, .NET user-secrets, or the MAXIO_DEFAULT_PRODUCT_FAMILY environment variable.");
        }
    }
}
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Maxio Advanced Billing implementation of <see cref="ISubscriptionBillingService"/>.
///
/// Identity model: the eShopOnWeb username (from the JWT) is used as the
/// Maxio customer <c>reference</c>. Usernames are stable, while Identity user
/// ids are not — the in-memory database regenerates them on every restart,
/// which would create duplicate customers.
///
/// Idempotency model (subscribe):
///  1. The customer is looked up by reference and created only if missing;
///     a lost creation race (422 "reference must be unique") falls back to
///     a re-lookup.
///  2. Before creating a subscription, the customer's existing subscriptions
///     are checked for a live enrollment in the same plan; the existing
///     subscription is returned instead of creating a duplicate.
///  3. A deterministic uniqueness token per (family, user, plan) guards the
///     create call itself: Maxio rejects a repeated token within 60 minutes
///     with 409, which is treated as a lost race and resolved by re-listing.
///
/// Payment model: subscriptions are created with payment collection method
/// "remittance" (invoiced at renewal, not auto-charged), so enrollment works
/// without capturing a payment method or going through 3-D Secure.
/// </summary>
public class MaxioSubscriptionService : ISubscriptionBillingService
{
    /// <summary>
    /// Subscription states that represent a live enrollment. A user with a
    /// subscription in one of these states is not enrolled again in the same
    /// plan. End-of-life states (canceled, expired, failed_to_create,
    /// trial_ended) allow a fresh enrollment.
    /// </summary>
    private static readonly HashSet<string> BlockingStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "active",
        "trialing",
        "assessing",
        "pending",
        "past_due",
        "soft_failure",
        "paused",
        "unpaid",
        "awaiting_signup",
        "on_hold"
    };

    /// <summary>
    /// Payment collection method used at enrollment. "remittance" bills by
    /// invoice at renewal instead of charging a stored payment method, which
    /// is what makes card-free signup possible on sites with relationship
    /// invoicing enabled.
    /// </summary>
    private const string PaymentCollectionMethod = "remittance";

    private readonly IMaxioBillingApi _api;
    private readonly IOptions<MaxioOptions> _options;
    private readonly IAppLogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        IMaxioBillingApi api,
        IOptions<MaxioOptions> options,
        IAppLogger<MaxioSubscriptionService> logger)
    {
        _api = api;
        _options = options;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var options = ValidatedOptions();

        var products = await _api.ListProductFamilyProductsAsync(options.ProductFamilyHandle!, cancellationToken);

        return products
            .Where(product => product.ArchivedAt == null)
            .Select(MapPlan)
            .ToList();
    }

    public async Task<SubscriptionResult> SubscribeAsync(string username, string? productHandle, CancellationToken cancellationToken = default)
    {
        var options = ValidatedOptions();

        var plans = (await _api.ListProductFamilyProductsAsync(options.ProductFamilyHandle!, cancellationToken))
            .Where(product => product.ArchivedAt == null)
            .ToList();

        if (plans.Count == 0)
        {
            throw new SubscriptionPlanNotFoundException(
                $"Product family '{options.ProductFamilyHandle}' does not contain any available subscription plans.");
        }

        var plan = ResolvePlan(plans, productHandle);
        var planHandle = plan.Handle
            ?? throw new SubscriptionPlanNotFoundException($"Subscription plan '{plan.Name}' has no API handle and cannot be subscribed to.");

        var customer = await EnsureCustomerAsync(username, cancellationToken);

        var existing = await FindLiveSubscriptionAsync(customer.Id, planHandle, cancellationToken);
        if (existing != null)
        {
            _logger.LogInformation(
                "User {Username} is already enrolled in plan {PlanHandle}; returning existing subscription {SubscriptionId}.",
                username, planHandle, existing.Id);

            return new SubscriptionResult(MapSubscription(existing), wasCreated: false);
        }

        var uniquenessToken = BuildUniquenessToken(options.ProductFamilyHandle!, username, planHandle);

        try
        {
            var created = await _api.CreateSubscriptionAsync(
                new MaxioSubscriptionCreate
                {
                    ProductHandle = planHandle,
                    CustomerId = customer.Id,
                    PaymentCollectionMethod = PaymentCollectionMethod
                },
                uniquenessToken,
                cancellationToken);

            var mapped = MapSubscription(created);

            _logger.LogInformation(
                "User {Username} enrolled in plan {PlanHandle}; subscription {SubscriptionId} is {State}.",
                username, planHandle, mapped.Id, mapped.State);

            return new SubscriptionResult(mapped, wasCreated: true);
        }
        catch (BillingApiException ex) when (ex.UpstreamStatusCode == 409)
        {
            // Lost a race: a concurrent request carrying the same uniqueness
            // token was accepted first. Re-list and return that subscription.
            _logger.LogWarning(
                "Duplicate submission detected while enrolling user {Username} in plan {PlanHandle}; re-checking existing subscriptions.",
                username, planHandle);

            var raced = await FindLiveSubscriptionAsync(customer.Id, planHandle, cancellationToken);
            if (raced != null)
            {
                return new SubscriptionResult(MapSubscription(raced), wasCreated: false);
            }

            throw;
        }
    }

    public async Task<IReadOnlyList<UserSubscription>> GetSubscriptionsAsync(string username, CancellationToken cancellationToken = default)
    {
        ValidatedOptions();

        // Read-only operation: never create a customer as a side effect.
        var customer = await _api.FindCustomerByReferenceAsync(username, cancellationToken);
        if (customer == null)
        {
            return Array.Empty<UserSubscription>();
        }

        var subscriptions = await _api.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.Select(MapSubscription).ToList();
    }

    private MaxioOptions ValidatedOptions()
    {
        var options = _options.Value;
        options.Validate();
        return options;
    }

    private static MaxioProduct ResolvePlan(IReadOnlyList<MaxioProduct> plans, string? productHandle)
    {
        if (string.IsNullOrWhiteSpace(productHandle))
        {
            // No plan requested: use the first plan in the family. The
            // default plan is a property of the configured catalog, not of
            // this build, so no handle is hard-coded.
            return plans[0];
        }

        return plans.FirstOrDefault(plan =>
                string.Equals(plan.Handle, productHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new SubscriptionPlanNotFoundException(
                $"Subscription plan '{productHandle}' was not found in the configured product family.");
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(string username, CancellationToken cancellationToken)
    {
        var existing = await _api.FindCustomerByReferenceAsync(username, cancellationToken);
        if (existing != null)
        {
            return existing;
        }

        try
        {
            return await _api.CreateCustomerAsync(
                new MaxioCustomerCreate
                {
                    FirstName = username,
                    LastName = "eShopOnWeb user",
                    Email = username,
                    Reference = username
                },
                cancellationToken);
        }
        catch (BillingApiException ex) when (ex.UpstreamStatusCode == 422 && IsDuplicateReferenceError(ex))
        {
            // Lost a race: the customer was created between our lookup and
            // our create. Reference uniqueness is enforced by Maxio.
            var created = await _api.FindCustomerByReferenceAsync(username, cancellationToken);
            if (created != null)
            {
                return created;
            }

            throw;
        }
    }

    private static bool IsDuplicateReferenceError(BillingApiException ex) =>
        ex.Message.Contains("must be unique", StringComparison.OrdinalIgnoreCase);

    private async Task<MaxioSubscription?> FindLiveSubscriptionAsync(long customerId, string planHandle, CancellationToken cancellationToken)
    {
        var subscriptions = await _api.ListCustomerSubscriptionsAsync(customerId, cancellationToken);

        return subscriptions.FirstOrDefault(subscription =>
            string.Equals(subscription.Product?.Handle, planHandle, StringComparison.OrdinalIgnoreCase) &&
            subscription.State != null &&
            BlockingStates.Contains(subscription.State));
    }

    /// <summary>
    /// Deterministic duplicate-prevention token for a (product family, user,
    /// plan) enrollment. Same logical signup ⇒ same token ⇒ Maxio rejects the
    /// duplicate with 409 inside its 60-minute dedupe window; different
    /// signups get different tokens.
    /// </summary>
    public static string BuildUniquenessToken(string productFamilyHandle, string username, string productHandle)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"eshoponweb|{productFamilyHandle}|{username}|{productHandle}"));
        return new Guid(hash.AsSpan(0, 16)).ToString();
    }

    private static SubscriptionPlan MapPlan(MaxioProduct product) => new()
    {
        Id = product.Id,
        Handle = product.Handle ?? string.Empty,
        Name = product.Name ?? string.Empty,
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit ?? string.Empty,
        RequireCreditCard = product.RequireCreditCard,
        Taxable = product.Taxable,
        InitialChargeInCents = product.InitialChargeInCents,
        TrialPriceInCents = product.TrialPriceInCents,
        TrialInterval = product.TrialInterval,
        TrialIntervalUnit = product.TrialIntervalUnit
    };

    private static UserSubscription MapSubscription(MaxioSubscription subscription)
    {
        var product = subscription.Product;

        return new UserSubscription
        {
            Id = subscription.Id,
            State = subscription.State ?? string.Empty,
            CustomerId = subscription.Customer?.Id ?? 0,
            Reference = subscription.Reference,
            ProductId = product?.Id,
            ProductHandle = product?.Handle,
            ProductName = product?.Name,
            PriceInCents = subscription.ProductPriceInCents != 0
                ? subscription.ProductPriceInCents
                : product?.PriceInCents ?? 0,
            Interval = product?.Interval ?? 0,
            IntervalUnit = product?.IntervalUnit ?? string.Empty,
            PaymentCollectionMethod = subscription.PaymentCollectionMethod ?? string.Empty,
            CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
            NextBillingDate = subscription.CurrentPeriodEndsAt,
            ActivatedAt = subscription.ActivatedAt,
            ExpiresAt = subscription.ExpiresAt,
            CreatedAt = subscription.CreatedAt,
            UpdatedAt = subscription.UpdatedAt
        };
    }
}
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Maxio.Models;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Idempotent subscription orchestration on top of <see cref="IMaxioBillingClient"/>.
/// <para>
/// Idempotency strategy: Maxio enforces uniqueness of customer and subscription references per
/// site, and the references are derived deterministically from the eShopOnWeb username. A
/// repeated sign-up (double-click, retry after failure, app restart) therefore converges on the
/// same Maxio records instead of creating duplicates:
/// </para>
/// <list type="number">
/// <item>The customer is looked up by reference and created only when absent; a create race
/// (422 on the unique reference) resolves by re-looking-up the winner.</item>
/// <item>Before creating a subscription, the customer's existing subscriptions are listed and
/// any non-end-of-life enrollment in the same plan is returned as-is.</item>
/// <item>The subscription is created with a deterministic reference; a 422 conflict resolves to
/// the concurrent winner, or — when an end-of-life subscription still holds the reference — to
/// a fresh subscription created without one.</item>
/// </list>
/// </summary>
public class MaxioSubscriptionService : IMaxioSubscriptionService
{
    private const string CustomerReferencePrefix = "eshopweb-customer-";
    private const string SubscriptionReferencePrefix = "eshopweb-subscription-";
    private const int HttpUnprocessableEntity = 422;

    /// <summary>
    /// End-of-life subscription states per the spec's Subscription-State schema. A subscription
    /// in one of these states does not count as an existing enrollment in its plan.
    /// </summary>
    private static readonly HashSet<string> EndOfLifeStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create",
        "trial_ended"
    };

    private readonly IMaxioBillingClient _client;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        IMaxioBillingClient client,
        IOptions<MaxioOptions> options,
        ILogger<MaxioSubscriptionService> logger)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        var familyHandle = RequireProductFamilyHandle();

        var products = await _client.ListProductsAsync(familyHandle, cancellationToken).ConfigureAwait(false);

        var plans = new List<SubscriptionPlan>();
        foreach (var product in products)
        {
            if (product.ArchivedAt is not null)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(product.Handle))
            {
                // Subscriptions are created by product handle (spec: Create-Subscription), so a
                // handle-less product cannot be subscribed to and is not offered as a plan.
                _logger.LogWarning(
                    "Skipping Maxio product {ProductId} ('{ProductName}') in family '{FamilyHandle}': it has no handle and cannot be subscribed to.",
                    product.Id, product.Name, familyHandle);
                continue;
            }

            plans.Add(new SubscriptionPlan(
                Handle: product.Handle,
                Name: string.IsNullOrWhiteSpace(product.Name) ? product.Handle : product.Name,
                Description: product.Description,
                PriceInCents: product.PriceInCents,
                Interval: product.Interval,
                IntervalUnit: product.IntervalUnit,
                RequiresPaymentMethod: product.RequireCreditCard));
        }

        return plans;
    }

    /// <inheritdoc />
    public async Task<UserSubscription> SubscribeAsync(SubscriptionSignupInfo signupInfo, string planHandle, CancellationToken cancellationToken = default)
    {
        if (signupInfo is null)
        {
            throw new ArgumentNullException(nameof(signupInfo));
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new ArgumentException("A plan handle is required to subscribe.", nameof(planHandle));
        }

        var customer = await EnsureCustomerAsync(signupInfo, cancellationToken).ConfigureAwait(false);

        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken).ConfigureAwait(false);
        var existing = subscriptions.FirstOrDefault(s => IsEnrollmentForPlan(s, planHandle) && !IsEndOfLife(s.State));
        if (existing is not null)
        {
            _logger.LogInformation(
                "User '{UserName}' is already enrolled in plan '{PlanHandle}' (Maxio subscription {SubscriptionId}, state '{State}'); no duplicate created.",
                signupInfo.UserName, planHandle, existing.Id, existing.State);
            return Map(existing);
        }

        var collectionMethod = await ResolveSignupCollectionMethodAsync(cancellationToken).ConfigureAwait(false);

        var reference = BuildSubscriptionReference(signupInfo.UserName, planHandle);
        try
        {
            var created = await _client.CreateSubscriptionAsync(planHandle, customer.Id, reference, collectionMethod, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} (state '{State}') for user '{UserName}' on plan '{PlanHandle}'.",
                created.Id, created.State, signupInfo.UserName, planHandle);
            return Map(created);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpUnprocessableEntity)
        {
            // Subscription references are unique per site. A 422 here means either (a) a
            // concurrent request already created the subscription, or (b) an end-of-life
            // subscription still holds the reference from a previous enrollment.
            var referenceHolder = await TryFindSubscriptionByReferenceAsync(reference, cancellationToken).ConfigureAwait(false);

            if (referenceHolder is not null && !IsEndOfLife(referenceHolder.State))
            {
                _logger.LogInformation(
                    "Concurrent enrollment detected for user '{UserName}' on plan '{PlanHandle}'; returning the existing Maxio subscription {SubscriptionId}.",
                    signupInfo.UserName, planHandle, referenceHolder.Id);
                return Map(referenceHolder);
            }

            if (referenceHolder is not null)
            {
                _logger.LogInformation(
                    "Maxio subscription reference '{Reference}' is held by an end-of-life subscription ({SubscriptionId}, state '{State}'); creating a new subscription without a reference.",
                    reference, referenceHolder.Id, referenceHolder.State);
                var recreated = await _client.CreateSubscriptionAsync(planHandle, customer.Id, null, collectionMethod, cancellationToken).ConfigureAwait(false);
                _logger.LogInformation(
                    "Created Maxio subscription {SubscriptionId} (state '{State}') for user '{UserName}' on plan '{PlanHandle}'.",
                    recreated.Id, recreated.State, signupInfo.UserName, planHandle);
                return Map(recreated);
            }

            // The 422 was for some other reason (e.g. an unknown product handle) — surface it.
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<UserSubscription>> GetSubscriptionsAsync(SubscriptionSignupInfo signupInfo, CancellationToken cancellationToken = default)
    {
        if (signupInfo is null)
        {
            throw new ArgumentNullException(nameof(signupInfo));
        }

        var customer = await _client.FindCustomerByReferenceAsync(BuildCustomerReference(signupInfo.UserName), cancellationToken).ConfigureAwait(false);
        if (customer is null)
        {
            // A GET must not create side effects: no Maxio customer yet means no subscriptions.
            _logger.LogDebug("No Maxio customer exists yet for user '{UserName}'; returning an empty subscription list.", signupInfo.UserName);
            return Array.Empty<UserSubscription>();
        }

        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken).ConfigureAwait(false);
        return subscriptions.Select(Map).ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(SubscriptionSignupInfo signupInfo, CancellationToken cancellationToken)
    {
        var reference = BuildCustomerReference(signupInfo.UserName);

        var existing = await _client.FindCustomerByReferenceAsync(reference, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            var created = await _client.CreateCustomerAsync(signupInfo.FirstName, signupInfo.LastName, signupInfo.Email, reference, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation(
                "Created Maxio customer {CustomerId} (reference '{Reference}') for eShopOnWeb user '{UserName}'.",
                created.Id, reference, signupInfo.UserName);
            return created;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpUnprocessableEntity)
        {
            // Customer references are unique per site: a concurrent request may have won the race.
            var raced = await TryFindCustomerByReferenceAsync(reference, cancellationToken).ConfigureAwait(false);
            if (raced is not null)
            {
                _logger.LogInformation(
                    "Concurrent customer creation detected for user '{UserName}'; using the existing Maxio customer {CustomerId}.",
                    signupInfo.UserName, raced.Id);
                return raced;
            }

            throw;
        }
    }

    private async Task<MaxioCustomer?> TryFindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            return await _client.FindCustomerByReferenceAsync(reference, cancellationToken).ConfigureAwait(false);
        }
        catch (MaxioApiException ex)
        {
            _logger.LogWarning(ex, "Failed to look up a Maxio customer by reference '{Reference}' while resolving a creation conflict.", reference);
            return null;
        }
    }

    private async Task<MaxioSubscription?> TryFindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            return await _client.FindSubscriptionByReferenceAsync(reference, cancellationToken).ConfigureAwait(false);
        }
        catch (MaxioApiException ex)
        {
            _logger.LogWarning(ex, "Failed to look up a Maxio subscription by reference '{Reference}' while resolving a creation conflict.", reference);
            return null;
        }
    }

    /// <summary>
    /// The eShopOnWeb sign-up flow never collects a payment method, so the site's default
    /// (typically "automatic") collection cannot complete a signup with a balance — Maxio
    /// rejects it with 422 ("No payment method was on file for the ... balance"). Signups
    /// therefore use the card-less collection method that matches the site's billing
    /// architecture, per the spec's Collection-Method schema: Relationship Invoicing sites
    /// accept "remittance" (invoices are issued; payment is not auto-attempted), while legacy
    /// Statements sites accept "invoice".
    /// </summary>
    private async Task<string> ResolveSignupCollectionMethodAsync(CancellationToken cancellationToken)
    {
        var site = await _client.GetSiteAsync(cancellationToken).ConfigureAwait(false);

        var method = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";

        _logger.LogDebug(
            "Creating subscriptions with payment collection method '{Method}' (site default: '{SiteDefault}', relationship invoicing enabled: {RelationshipInvoicingEnabled}).",
            method, site.DefaultPaymentCollectionMethod, site.RelationshipInvoicingEnabled);

        return method;
    }

    private string RequireProductFamilyHandle()
    {
        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new MaxioConfigurationException(
                $"Maxio:ProductFamilyHandle is not configured. Set it in the \"{MaxioOptions.SectionName}\" configuration section (e.g. load the MAXIO_DEFAULT_PRODUCT_FAMILY environment variable) so subscription plans can be listed.");
        }

        return _options.ProductFamilyHandle.Trim();
    }

    private static string BuildCustomerReference(string userName) => $"{CustomerReferencePrefix}{userName}";

    private static string BuildSubscriptionReference(string userName, string planHandle) =>
        $"{SubscriptionReferencePrefix}{userName}-{planHandle}";

    private static bool IsEnrollmentForPlan(MaxioSubscription subscription, string planHandle)
    {
        // Per the spec, subscriptions without an associated product return 'product' as null;
        // those cannot be matched to a plan by handle.
        var product = subscription.Product;
        return product is not null &&
            string.Equals(product.Handle, planHandle, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsEndOfLife(string? state) =>
        state is not null && EndOfLifeStates.Contains(state);

    private static UserSubscription Map(MaxioSubscription subscription) => new(
        Id: subscription.Id,
        State: subscription.State ?? string.Empty,
        PlanHandle: subscription.Product?.Handle,
        PlanName: subscription.Product?.Name,
        PriceInCents: subscription.ProductPriceInCents,
        Interval: subscription.Product?.Interval,
        IntervalUnit: subscription.Product?.IntervalUnit,
        NextBillingDate: subscription.CurrentPeriodEndsAt,
        CreatedAt: subscription.CreatedAt,
        ActivatedAt: subscription.ActivatedAt,
        ExpiresAt: subscription.ExpiresAt);
}
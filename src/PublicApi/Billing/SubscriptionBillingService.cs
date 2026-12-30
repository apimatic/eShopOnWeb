using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The subscription use cases (plans, subscribe, my subscriptions, switch, cancel) with Maxio as the system of
/// record. Owns the call budgets, the cross-operation checks (plan offered, subscription owned) and the
/// repeat-safety of every write (through <see cref="Converge"/>). Nothing is stored locally: every answer
/// comes from Maxio.
/// </summary>
public class SubscriptionBillingService
{
    /// <summary>Total budget for a read use case; linked to the caller's abort token.</summary>
    public static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(30);

    /// <summary>Total budget for a write use case; deliberately NOT linked to the caller's abort token.</summary>
    public static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(45);

    /// <summary>States in which a subscription has ended; anything else (including an unknown state) is live.</summary>
    private static readonly HashSet<string> EndedStates = new(StringComparer.Ordinal)
    {
        SubscriptionState.Canceled.Value,
        SubscriptionState.Expired.Value,
        SubscriptionState.FailedToCreate.Value,
        SubscriptionState.OnHold.Value,
        SubscriptionState.Suspended.Value,
        SubscriptionState.TrialEnded.Value,
    };

    private readonly MaxioBillingGateway _gateway;
    private readonly Converge _converge;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<SubscriptionBillingService> _logger;

    public SubscriptionBillingService(
        MaxioBillingGateway gateway,
        Converge converge,
        UserManager<ApplicationUser> userManager,
        ILogger<SubscriptionBillingService> logger)
    {
        _gateway = gateway;
        _converge = converge;
        _userManager = userManager;
        _logger = logger;
    }

    public static bool IsEnded(string? state) => state is not null && EndedStates.Contains(state);

    // ---------------------------------------------------------------- reads

    public async Task<PlanCatalog> GetPlansAsync(CancellationToken requestAborted)
    {
        using var budget = ReadBudgetFor(requestAborted);
        return await _gateway.ListPlansAsync(budget.Token);
    }

    public async Task<IReadOnlyList<BillingSubscription>> GetMySubscriptionsAsync(ClaimsPrincipal user, CancellationToken requestAborted)
    {
        var reference = CustomerReference(user);
        using var budget = ReadBudgetFor(requestAborted);

        // A read never creates a customer: no customer simply means no subscriptions yet.
        var customer = await _gateway.FindCustomerByReferenceAsync(reference, budget.Token);
        if (customer is null)
        {
            return Array.Empty<BillingSubscription>();
        }

        var subscriptions = await _gateway.ListCustomerSubscriptionsAsync(customer.Id, budget.Token);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).ToList();
    }

    // ---------------------------------------------------------------- writes

    /// <summary>
    /// Subscribes the caller to <paramref name="planHandle"/>. Idempotent per (user, plan): a repeat while a live
    /// subscription to that plan exists returns it instead of creating another.
    /// </summary>
    public async Task<SubscriptionWriteResult> SubscribeAsync(ClaimsPrincipal user, string planHandle)
    {
        var reference = CustomerReference(user);
        using var budget = new CancellationTokenSource(WriteBudget);
        var ct = budget.Token;

        var plan = await RequireOfferedPlanAsync(planHandle, ct);
        var customer = await EnsureCustomerAsync(user, reference, ct);

        var (subscription, created) = await _converge.Once(
            $"subscribe|{reference}|{plan.Handle}",
            find: async t => FindLiveSubscriptionTo(await _gateway.ListCustomerSubscriptionsAsync(customer.Id, t), reference, plan.Handle),
            write: t => _gateway.CreateSubscriptionAsync(customer.Id, plan.Handle, t),
            ct);

        _logger.LogInformation("Subscribe {Reference} → {Plan}: subscription {SubscriptionId} ({Outcome}), state {State}.",
            reference, plan.Handle, subscription.Id, created ? "created" : "existing", subscription.State);
        return new SubscriptionWriteResult(subscription, created);
    }

    /// <summary>Moves one of the caller's subscriptions to <paramref name="planHandle"/> immediately.</summary>
    public async Task<SubscriptionWriteResult> SwitchPlanAsync(ClaimsPrincipal user, int subscriptionId, string planHandle)
    {
        var reference = CustomerReference(user);
        using var budget = new CancellationTokenSource(WriteBudget);
        var ct = budget.Token;

        var plan = await RequireOfferedPlanAsync(planHandle, ct);
        var owned = await RequireOwnedSubscriptionAsync(reference, subscriptionId, ct);

        var (subscription, written) = await _converge.Once(
            $"subscription|{subscriptionId}",
            find: async t =>
            {
                var current = await _gateway.ReadSubscriptionAsync(subscriptionId, t);
                return current is not null && current.PlanHandle == plan.Handle && current.PendingPlanHandle is null ? current : null;
            },
            write: t =>
            {
                if (IsEnded(owned.State))
                {
                    throw new SubscriptionRequestException(HttpStatusCode.Conflict,
                        $"Subscription {subscriptionId} is {owned.State}; only a live subscription can switch plans.");
                }

                return _gateway.ChangeProductAsync(subscriptionId, plan.Handle, t);
            },
            ct);

        _logger.LogInformation("Switch {Reference} subscription {SubscriptionId} → {Plan} ({Outcome}).",
            reference, subscriptionId, plan.Handle, written ? "changed" : "already on plan");
        return new SubscriptionWriteResult(subscription, written);
    }

    /// <summary>Cancels one of the caller's subscriptions immediately. Canceling a canceled subscription succeeds.</summary>
    public async Task<SubscriptionWriteResult> CancelAsync(ClaimsPrincipal user, int subscriptionId)
    {
        var reference = CustomerReference(user);
        using var budget = new CancellationTokenSource(WriteBudget);
        var ct = budget.Token;

        await RequireOwnedSubscriptionAsync(reference, subscriptionId, ct);

        var (subscription, written) = await _converge.Once(
            $"subscription|{subscriptionId}",
            find: async t =>
            {
                var current = await _gateway.ReadSubscriptionAsync(subscriptionId, t);
                return current?.State == SubscriptionState.Canceled.Value ? current : null;
            },
            write: t => _gateway.CancelSubscriptionAsync(subscriptionId, t),
            ct);

        _logger.LogInformation("Cancel {Reference} subscription {SubscriptionId} ({Outcome}).",
            reference, subscriptionId, written ? "canceled" : "already canceled");
        return new SubscriptionWriteResult(subscription, written);
    }

    // ---------------------------------------------------------------- steps

    /// <summary>
    /// The Maxio customer for the caller, created on first need. Keyed by the customer <c>reference</c>, which Maxio
    /// holds unique, so concurrent or repeated calls converge on one customer.
    /// </summary>
    private async Task<BillingCustomer> EnsureCustomerAsync(ClaimsPrincipal user, string reference, CancellationToken ct)
    {
        var (customer, created) = await _converge.Once(
            $"customer|{reference}",
            find: t => _gateway.FindCustomerByReferenceAsync(reference, t),
            write: async t =>
            {
                var email = await ResolveEmailAsync(user, reference);
                var (firstName, lastName) = NamesFor(email);
                return await _gateway.CreateCustomerAsync(reference, email, firstName, lastName, t);
            },
            ct);

        if (created)
        {
            _logger.LogInformation("Created Maxio customer {CustomerId} for {Reference}.", customer.Id, reference);
        }

        return customer;
    }

    /// <summary>Cross-operation invariant: a plan handle must be one the plan list offers.</summary>
    private async Task<BillingPlan> RequireOfferedPlanAsync(string planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new SubscriptionRequestException(HttpStatusCode.BadRequest, "A plan handle is required.");
        }

        var catalog = await _gateway.ListPlansAsync(ct);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.Ordinal));
        if (plan is not null)
        {
            return plan;
        }

        if (catalog.Truncated)
        {
            throw new BillingProviderException("ListProductsForProductFamily", BillingFailureKind.ProviderError,
                "The plan list could not be read completely; try again later.");
        }

        throw new SubscriptionRequestException(HttpStatusCode.BadRequest, $"'{planHandle}' is not an available subscription plan.");
    }

    /// <summary>
    /// Cross-operation invariant: the subscription id must be one of the caller's own subscriptions. Anything
    /// else is reported as 404 so other shoppers' ids are not disclosed.
    /// </summary>
    private async Task<BillingSubscription> RequireOwnedSubscriptionAsync(string reference, int subscriptionId, CancellationToken ct)
    {
        var customer = await _gateway.FindCustomerByReferenceAsync(reference, ct);
        var owned = customer is null
            ? null
            : (await _gateway.ListCustomerSubscriptionsAsync(customer.Id, ct)).FirstOrDefault(s => s.Id == subscriptionId);

        return owned ?? throw new SubscriptionRequestException(HttpStatusCode.NotFound, $"Subscription {subscriptionId} was not found.");
    }

    private static BillingSubscription? FindLiveSubscriptionTo(IReadOnlyList<BillingSubscription> subscriptions, string reference, string planHandle) =>
        subscriptions
            .Where(s => s.PlanHandle == planHandle
                        && !IsEnded(s.State)
                        && (s.CustomerReference is null || s.CustomerReference == reference))
            .OrderByDescending(s => s.CreatedAt)
            .ThenByDescending(s => s.Id)
            .FirstOrDefault();

    /// <summary>
    /// The Maxio customer reference for the caller: the eShopOnWeb user name carried in the JWT's name claim. It is
    /// the identity eShopOnWeb already keys shoppers by (e.g. basket buyer id) and, unlike the Identity row id, is
    /// stable across databases.
    /// </summary>
    private static string CustomerReference(ClaimsPrincipal user)
    {
        var name = user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new SubscriptionRequestException(HttpStatusCode.Unauthorized, "The access token does not identify a user.");
        }

        return name.Trim();
    }

    private async Task<string> ResolveEmailAsync(ClaimsPrincipal user, string reference)
    {
        var account = await _userManager.FindByNameAsync(reference);
        var email = account?.Email ?? user.FindFirst(ClaimTypes.Email)?.Value ?? (reference.Contains('@') ? reference : null);
        return string.IsNullOrWhiteSpace(email)
            ? throw new SubscriptionRequestException(HttpStatusCode.BadRequest, "Your account has no email address; billing requires one.")
            : email;
    }

    /// <summary>eShopOnWeb accounts carry no personal names; Maxio requires both, so derive them from the email.</summary>
    private static (string FirstName, string LastName) NamesFor(string email)
    {
        var local = email.Split('@')[0];
        return (string.IsNullOrWhiteSpace(local) ? "eShop" : local, "eShopOnWeb Shopper");
    }

    private static CancellationTokenSource ReadBudgetFor(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(ReadBudget);
        return cts;
    }
}

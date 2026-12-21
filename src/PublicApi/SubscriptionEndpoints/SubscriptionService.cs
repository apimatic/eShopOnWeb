using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Orchestrates the subscription billing hero flow for the caller identified by a JWT:
/// resolves the Identity user, ensures a Maxio customer exists for them (idempotently),
/// and enrolls/reads their subscriptions.
/// </summary>
public class SubscriptionService
{
    private const string BillingOrganization = "eShopOnWeb";

    /// <summary>Subscription states that mean the subscription can no longer be resumed by the caller.</summary>
    private static readonly string[] TerminalStates = { "canceled", "expired" };

    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ISubscriptionBillingClient _billingClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        UserManager<ApplicationUser> userManager,
        ISubscriptionBillingClient billingClient,
        Microsoft.Extensions.Options.IOptions<MaxioOptions> options,
        ILogger<SubscriptionService> logger)
    {
        _userManager = userManager;
        _billingClient = billingClient;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>Lists the plans available for subscription in the configured product family.</summary>
    public Task<IReadOnlyList<BillingPlanInfo>> GetPlansAsync(CancellationToken cancellationToken = default)
        => _billingClient.ListPlansAsync(cancellationToken);

    /// <summary>
    /// Subscribes the caller to a plan. Idempotent: repeated calls for the same user and
    /// plan return the existing live subscription instead of creating another one.
    /// </summary>
    /// <param name="principal">The authenticated caller (from the JWT).</param>
    /// <param name="requestedPlanHandle">Plan handle requested by the caller, if any.</param>
    public async Task<SubscriptionResult> SubscribeAsync(ClaimsPrincipal principal, string? requestedPlanHandle, CancellationToken cancellationToken = default)
    {
        var user = await ResolveUserAsync(principal, cancellationToken)
            ?? throw new BillingCallerNotFoundException();

        var plans = await _billingClient.ListPlansAsync(cancellationToken);

        var plan = ResolvePlan(plans, requestedPlanHandle);

        var customer = await EnsureCustomerAsync(user, cancellationToken);

        // Idempotency layer 1: a live subscription already recorded under this user+plan
        // reference (or under any other reference, e.g. created via the Maxio UI) is
        // returned as-is instead of creating a duplicate.
        var existing = await _billingClient.FindSubscriptionAsync(BuildSubscriptionReference(user, plan.Handle), cancellationToken);
        if (existing is not null && !IsTerminalState(existing.State))
        {
            _logger.LogInformation("Caller {UserId} already has live Maxio subscription {SubscriptionId} for plan {PlanHandle}; returning it.",
                user.Id, existing.Id, plan.Handle);
            return new SubscriptionResult(existing, Created: false);
        }

        var liveForPlan = (await _billingClient.ListSubscriptionsAsync(customer.Id, cancellationToken))
            .FirstOrDefault(s => IsLiveState(s.State) &&
                               string.Equals(s.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase));
        if (liveForPlan is not null)
        {
            return new SubscriptionResult(liveForPlan, Created: false);
        }

        // Idempotency layer 2: when the deterministic reference was used before by a
        // subscription that has since reached a terminal state, Maxio will reject a new
        // subscription with the same reference (references must be unique), so mint a
        // fresh one for the re-subscription.
        var subscriptionReference = BuildSubscriptionReference(user, plan.Handle);
        if (existing is not null)
        {
            subscriptionReference = $"{subscriptionReference}-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}";
        }

        var subscription = await _billingClient.CreateSubscriptionAsync(
            new BillingSubscriptionRequest(customer.Reference ?? customer.Id.ToString(), plan.Handle, subscriptionReference),
            cancellationToken);

        return new SubscriptionResult(subscription, Created: true);
    }

    /// <summary>
    /// Lists all subscriptions (any state) belonging to the caller. Returns an empty list
    /// when the caller has never been enrolled in the billing system.
    /// </summary>
    public async Task<IReadOnlyList<BillingSubscriptionInfo>> GetMySubscriptionsAsync(ClaimsPrincipal principal, CancellationToken cancellationToken = default)
    {
        var user = await ResolveUserAsync(principal, cancellationToken)
            ?? throw new BillingCallerNotFoundException();

        var reference = user.Id.ToString();
        var customer = await _billingClient.FindCustomerAsync(reference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<BillingSubscriptionInfo>();
        }

        var subscriptions = await _billingClient.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .ToList();
    }

    private async Task<ApplicationUser?> ResolveUserAsync(ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        var userName = GetUserName(principal);
        if (string.IsNullOrWhiteSpace(userName))
        {
            _logger.LogWarning("Authenticated request did not contain a usable user name claim.");
            return null;
        }

        return await _userManager.FindByNameAsync(userName);
    }

    private async Task<BillingCustomerInfo> EnsureCustomerAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var reference = user.Id.ToString();
        var email = user.Email ?? user.UserName
            ?? throw new BillingCallerNotFoundException();

        // eShopOnWeb identities carry no personal name, so derive a deterministic
        // one: the e-mail local part is the user-chosen identifier and "eShop" marks
        // the account's provenance. Maxio requires non-blank first/last names.
        var localPart = email.Split('@')[0];

        return await _billingClient.EnsureCustomerAsync(
            new BillingCustomerSeed(reference, email, FirstName: localPart, LastName: "eShop", Organization: BillingOrganization),
            cancellationToken);
    }

    private BillingPlanInfo ResolvePlan(IReadOnlyList<BillingPlanInfo> plans, string? requestedPlanHandle)
    {
        var handle = !string.IsNullOrWhiteSpace(requestedPlanHandle)
            ? requestedPlanHandle.Trim()
            : _options.DefaultProductHandle;

        if (string.IsNullOrWhiteSpace(handle))
        {
            if (plans.Count == 1)
            {
                return plans[0];
            }

            throw new BillingPlanSelectionException(
                "No plan was specified and the configured product family contains more than one plan. " +
                $"Available plans: {string.Join(", ", plans.Select(p => p.Handle))}.");
        }

        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            throw new BillingPlanSelectionException(
                $"Plan '{handle}' is not available in the configured product family. " +
                $"Available plans: {string.Join(", ", plans.Select(p => p.Handle))}.");
        }

        return plan;
    }

    /// <summary>
    /// Deterministic, collision-resistant reference for a user+plan subscription.
    /// Maxio enforces reference uniqueness per site, which is what makes subscription
    /// creation idempotent under double clicks and retries.
    /// </summary>
    private static string BuildSubscriptionReference(ApplicationUser user, string planHandle)
        => $"{user.Id}-{planHandle}";

    private static bool IsTerminalState(string? state) =>
        state is not null && TerminalStates.Contains(state, StringComparer.OrdinalIgnoreCase);

    private static bool IsLiveState(string? state) => state is not null && !IsTerminalState(state);

    /// <summary>
    /// Extracts the user name from the JWT. Handles both the raw ClaimTypes.Name claim and
    /// the shortened names produced by JwtSecurityTokenHandler inbound claim mapping.
    /// </summary>
    private static string? GetUserName(ClaimsPrincipal principal)
    {
        foreach (var claimType in new[] { ClaimTypes.Name, "unique_name", "name" })
        {
            var value = principal.FindFirst(claimType)?.Value;
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return principal.Identity?.Name;
    }
}

/// <summary>Result of a subscribe operation: the subscription plus whether it was newly created.</summary>
public sealed record SubscriptionResult(BillingSubscriptionInfo Subscription, bool Created);

/// <summary>Thrown when the authenticated caller cannot be resolved to an Identity user.</summary>
public class BillingCallerNotFoundException : Exception
{
    public BillingCallerNotFoundException()
        : base("The authenticated user could not be found in the identity store.")
    {
    }
}

/// <summary>Thrown when the requested plan cannot be resolved to an available plan.</summary>
public class BillingPlanSelectionException : Exception
{
    public BillingPlanSelectionException(string message) : base(message)
    {
    }
}
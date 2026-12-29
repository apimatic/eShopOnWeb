using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanView(string Handle, string? Name, long? PriceInCents, int? Interval, string? IntervalUnit);

public record PlansView(IReadOnlyList<PlanView> Plans, bool Truncated);

public record SubscriptionView(
    int SubscriptionId,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    string State,
    DateTimeOffset? NextBillingDate);

/// <summary>Subscribe / switch / cancel orchestration for the signed-in shopper.</summary>
public class SubscriptionService
{
    private const string LastNamePlaceholder = "Shopper"; // eShop identities hold no real name

    private readonly MaxioGateway _gateway;
    private readonly Turns _turns;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioGateway gateway, Turns turns, UserManager<ApplicationUser> userManager,
        ILogger<SubscriptionService> logger)
    {
        _gateway = gateway;
        _turns = turns;
        _userManager = userManager;
        _logger = logger;
    }

    // One user is always one reference string.
    public static string ReferenceFor(string username) => "eshop:" + username.Trim().ToLowerInvariant();

    private static bool IsLive(Subscription s) => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing;

    private static bool IsStuck(Subscription s) =>
        s.State == SubscriptionState.PastDue || s.State == SubscriptionState.SoftFailure || s.State == SubscriptionState.Unpaid
        || s.State == SubscriptionState.Paused || s.State == SubscriptionState.OnHold || s.State == SubscriptionState.Suspended
        || s.State == SubscriptionState.Pending || s.State == SubscriptionState.Assessing || s.State == SubscriptionState.AwaitingSignup;

    private bool InFamily(Subscription s) =>
        string.Equals(s.Product?.ProductFamily?.Handle, _gateway.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase);

    private static SubscriptionView ToView(Subscription s) => new(
        s.Id ?? 0,
        s.Product?.Handle,
        s.Product?.Name,
        s.ProductPriceInCents ?? s.Product?.PriceInCents,
        s.Product?.Interval,
        s.Product?.IntervalUnit?.Value,
        s.State?.Value ?? "unknown",
        s.State == SubscriptionState.Canceled ? null : s.NextAssessmentAt);

    // ---------------------------------------------------------------- plans

    public async Task<PlansView> ListPlans(CancellationToken ct)
    {
        var (plans, truncated) = await _gateway.ListOfferedPlans(ct);
        return new PlansView(
            plans.Where(p => !string.IsNullOrEmpty(p.Handle))
                .Select(p => new PlanView(p.Handle!, p.Name, p.PriceInCents, p.Interval, p.IntervalUnit?.Value)).ToList(),
            truncated);
    }

    /// <summary>The plan handle must be one the configured product family offers.</summary>
    private async Task<string> RequireOfferedPlan(string? planHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
            throw new MaxioException(MaxioFailure.BadRequest, "planHandle is required.");
        var wanted = planHandle.Trim();
        var (plans, truncated) = await _gateway.ListOfferedPlans(ct);
        var match = plans.FirstOrDefault(p => string.Equals(p.Handle, wanted, StringComparison.Ordinal));
        if (match?.Handle is not null)
            return match.Handle;
        if (truncated) // cannot prove "not offered"
            throw new MaxioException(MaxioFailure.Unavailable, "The plan catalog could not be read completely.");
        throw new MaxioException(MaxioFailure.BadRequest, $"Plan '{wanted}' is not offered.");
    }

    // ------------------------------------------------------------ subscribe

    public async Task<(SubscriptionView Subscription, bool Created)> Subscribe(string username, string? planHandle, CancellationToken ct)
    {
        var handle = await RequireOfferedPlan(planHandle, ct);
        var reference = ReferenceFor(username);
        var customerId = await EnsureCustomer(username, reference, ct);

        return await _turns.Take("sub|" + reference + "|" + handle, async () =>
        {
            var existing = await FindForPlan(customerId, handle, ct);
            if (existing is not null && IsLive(existing))
                return (ToView(existing), false);
            if (existing is not null && IsStuck(existing))
                throw new MaxioException(MaxioFailure.Conflict,
                    "An existing subscription to this plan is not active; resolve it before subscribing again.");

            try
            {
                var created = await _gateway.CreateSubscription(customerId, handle);
                _logger.LogInformation("Subscription {SubscriptionId} created on plan {Plan}", created.Id, handle);
                return (ToView(created), true);
            }
            catch (MaxioException ex) when (ex.Failure is MaxioFailure.UnknownOutcome or MaxioFailure.Refused)
            {
                // Dropped call, or a refusal that may mean "it exists": read once more.
                var now = await FindForPlan(customerId, handle, ct);
                if (now is not null && IsLive(now))
                {
                    _logger.LogInformation("Subscribe on plan {Plan} confirmed by re-read after {Failure}", handle, ex.Failure);
                    return (ToView(now), false);
                }
                throw;
            }
        }, ct);
    }

    private async Task<Subscription?> FindForPlan(int customerId, string handle, CancellationToken ct)
    {
        var subs = await _gateway.ListCustomerSubscriptions(customerId, ct);
        var forPlan = subs.Where(s => InFamily(s) && string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal)).ToList();
        return forPlan.FirstOrDefault(IsLive) ?? forPlan.FirstOrDefault(IsStuck);
    }

    private Task<int> EnsureCustomer(string username, string reference, CancellationToken ct) =>
        _turns.Take("cust|" + reference, async () =>
        {
            var found = await _gateway.FindCustomer(reference, ct);
            if (found?.Id is int existingId)
                return existingId;

            var user = await _userManager.FindByNameAsync(username);
            var email = !string.IsNullOrWhiteSpace(user?.Email) ? user!.Email!
                : username.Contains('@') ? username : null;
            if (email is null)
                throw new MaxioException(MaxioFailure.BadRequest, "Your account has no email address, which billing requires.");
            var firstName = email.Split('@')[0];

            try
            {
                var created = await _gateway.CreateCustomer(reference, firstName, LastNamePlaceholder, email);
                return created.Id ?? throw new MaxioException(MaxioFailure.UnknownOutcome, "Billing returned no customer id.");
            }
            catch (MaxioException ex) when (ex.Failure is MaxioFailure.UnknownOutcome or MaxioFailure.Refused)
            {
                var again = await _gateway.FindCustomer(reference, ct);
                if (again?.Id is int id)
                    return id;
                throw;
            }
        }, ct);

    // ------------------------------------------------------- my subscriptions

    public async Task<IReadOnlyList<SubscriptionView>> MySubscriptions(string username, CancellationToken ct)
    {
        var customer = await _gateway.FindCustomer(ReferenceFor(username), ct);
        if (customer?.Id is not int id)
            return Array.Empty<SubscriptionView>();
        var subs = await _gateway.ListCustomerSubscriptions(id, ct);
        return subs.Where(InFamily).Select(ToView).ToList();
    }

    // ----------------------------------------------------------- switch/cancel

    /// <summary>Reads the subscription and proves it belongs to the caller; otherwise "not found".</summary>
    private async Task<Subscription> ReadOwned(string username, int subscriptionId, CancellationToken ct)
    {
        var sub = await _gateway.ReadSubscription(subscriptionId, ct);
        if (sub is null
            || !string.Equals(sub.Customer?.Reference, ReferenceFor(username), StringComparison.Ordinal)
            || !InFamily(sub))
            throw new MaxioException(MaxioFailure.NotFound, "Subscription not found.");
        return sub;
    }

    public async Task<SubscriptionView> Switch(string username, int subscriptionId, string? planHandle, CancellationToken ct)
    {
        var handle = await RequireOfferedPlan(planHandle, ct);
        return await _turns.Take("sw|" + subscriptionId, async () =>
        {
            var sub = await ReadOwned(username, subscriptionId, ct);
            if (IsLive(sub) && string.Equals(sub.Product?.Handle, handle, StringComparison.Ordinal))
                return ToView(sub);
            if (!IsLive(sub))
                throw new MaxioException(MaxioFailure.Conflict, "Only an active subscription can switch plans.");

            try
            {
                var moved = await _gateway.MigrateSubscription(subscriptionId, handle);
                _logger.LogInformation("Subscription {SubscriptionId} switched to plan {Plan}", subscriptionId, handle);
                return ToView(moved);
            }
            catch (MaxioException ex) when (ex.Failure is MaxioFailure.UnknownOutcome)
            {
                var now = await _gateway.ReadSubscription(subscriptionId, ct);
                if (now is not null && IsLive(now) && string.Equals(now.Product?.Handle, handle, StringComparison.Ordinal))
                    return ToView(now);
                throw;
            }
        }, ct);
    }

    public async Task<SubscriptionView> Cancel(string username, int subscriptionId, CancellationToken ct) =>
        await _turns.Take("cx|" + subscriptionId, async () =>
        {
            var sub = await ReadOwned(username, subscriptionId, ct);
            if (sub.State == SubscriptionState.Canceled)
                return ToView(sub);

            try
            {
                var canceled = await _gateway.CancelSubscription(subscriptionId);
                _logger.LogInformation("Subscription {SubscriptionId} canceled", subscriptionId);
                return ToView(canceled);
            }
            catch (MaxioException ex) when (ex.Failure is MaxioFailure.UnknownOutcome or MaxioFailure.Refused)
            {
                var now = await _gateway.ReadSubscription(subscriptionId, ct);
                if (now?.State == SubscriptionState.Canceled)
                    return ToView(now);
                throw;
            }
        }, ct);
}

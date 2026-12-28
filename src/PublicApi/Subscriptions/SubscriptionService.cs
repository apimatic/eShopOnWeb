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

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public class SubscriptionService
{
    private const string CustomerReferencePrefix = "eshop-user-";
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(40);

    private readonly MaxioGateway _maxio;
    private readonly Converge _converge;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(MaxioGateway maxio, Converge converge, UserManager<ApplicationUser> users,
        ILogger<SubscriptionService> logger)
    {
        _maxio = maxio;
        _converge = converge;
        _users = users;
        _logger = logger;
    }

    public Task<IReadOnlyList<PlanDto>> GetPlansAsync(CancellationToken ct) =>
        Bounded(false, async t =>
        {
            var plans = await LoadPlansAsync(t);
            return (IReadOnlyList<PlanDto>)plans.Select(ToDto).ToList();
        }, ct);

    public Task<SubscriptionDto> SubscribeAsync(string? userName, string? planHandle, CancellationToken ct) =>
        Bounded(true, async t =>
        {
            var user = await ResolveUserAsync(userName);
            await RequirePlanAsync(planHandle, t);
            var customer = await EnsureCustomerAsync(user, t);
            var handle = planHandle!;
            var sub = await _converge.Once($"sub:{customer.Id}:{handle}",
                async c => (await _maxio.ListSubscriptionsAsync(customer.Id!.Value, c))
                    .FirstOrDefault(s => IsLive(s) && string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal)),
                async c =>
                {
                    var created = await _maxio.CreateSubscriptionAsync(customer.Id!.Value, handle, c);
                    _logger.LogInformation("Subscription {SubscriptionId} created for customer {CustomerId} on {Plan}",
                        created.Id, customer.Id, handle);
                    return created;
                }, t);
            return ToDto(sub);
        }, ct);

    public Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string? userName, CancellationToken ct) =>
        Bounded(false, async t =>
        {
            var user = await ResolveUserAsync(userName);
            var customer = await _maxio.FindCustomerAsync(ReferenceFor(user), t);
            if (customer is null) return (IReadOnlyList<SubscriptionDto>)Array.Empty<SubscriptionDto>();
            var subs = await OwnSubscriptionsAsync(customer, t);
            return (IReadOnlyList<SubscriptionDto>)subs.Select(ToDto).ToList();
        }, ct);

    public Task<SubscriptionDto> SwitchAsync(string? userName, int subscriptionId, string? planHandle, CancellationToken ct) =>
        Bounded(true, async t =>
        {
            var user = await ResolveUserAsync(userName);
            await RequirePlanAsync(planHandle, t);
            var handle = planHandle!;
            await RequireOwnedAsync(user, subscriptionId, t);
            var sub = await _converge.Once($"switch:{subscriptionId}:{handle}",
                async c =>
                {
                    var current = await _maxio.ReadSubscriptionAsync(subscriptionId, c);
                    return IsLive(current) && string.Equals(current.Product?.Handle, handle, StringComparison.Ordinal) ? current : null;
                },
                async c =>
                {
                    var moved = await _maxio.MigrateAsync(subscriptionId, handle, c);
                    _logger.LogInformation("Subscription {SubscriptionId} moved to {Plan}", subscriptionId, handle);
                    return moved;
                }, t);
            return ToDto(sub);
        }, ct);

    public Task<SubscriptionDto> CancelAsync(string? userName, int subscriptionId, CancellationToken ct) =>
        Bounded(true, async t =>
        {
            var user = await ResolveUserAsync(userName);
            await RequireOwnedAsync(user, subscriptionId, t);
            var sub = await _converge.Once($"cancel:{subscriptionId}",
                async c =>
                {
                    var current = await _maxio.ReadSubscriptionAsync(subscriptionId, c);
                    return IsEnded(current) ? current : null;
                },
                async c =>
                {
                    var canceled = await _maxio.CancelAsync(subscriptionId, c);
                    _logger.LogInformation("Subscription {SubscriptionId} canceled", subscriptionId);
                    return canceled;
                }, t);
            return ToDto(sub);
        }, ct);

    // ---- helpers ----

    private async Task<ApplicationUser> ResolveUserAsync(string? userName)
    {
        var user = string.IsNullOrWhiteSpace(userName) ? null : await _users.FindByNameAsync(userName);
        return user ?? throw new SubscriptionException(401, "Unknown user.");
    }

    private static string ReferenceFor(ApplicationUser user) => CustomerReferencePrefix + user.Id;

    private async Task<Customer> EnsureCustomerAsync(ApplicationUser user, CancellationToken ct)
    {
        var reference = ReferenceFor(user);
        var email = string.IsNullOrWhiteSpace(user.Email) ? user.UserName! : user.Email;
        var local = email.Split('@')[0];
        return await _converge.Once("cust:" + reference,
            c => _maxio.FindCustomerAsync(reference, c),
            async c =>
            {
                var created = await _maxio.CreateCustomerAsync(reference, email, string.IsNullOrWhiteSpace(local) ? "Shopper" : local, "Shopper", c);
                _logger.LogInformation("Maxio customer {CustomerId} created for reference {Reference}", created.Id, reference);
                return created;
            }, ct);
    }

    private async Task<IReadOnlyList<Product>> LoadPlansAsync(CancellationToken ct)
    {
        var (plans, complete) = await _maxio.ListPlansAsync(ct);
        if (!complete) throw new SubscriptionException(502, "The plan list could not be read completely.");
        return plans;
    }

    // the plans list is the legal set of handles for subscribe/switch
    private async Task RequirePlanAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new SubscriptionException(400, "A plan handle is required.");
        var plans = await LoadPlansAsync(ct);
        if (!plans.Any(p => string.Equals(p.Handle, handle, StringComparison.Ordinal)))
            throw new SubscriptionException(400, $"'{handle}' is not an available plan.");
    }

    private async Task<IReadOnlyList<Subscription>> OwnSubscriptionsAsync(Customer customer, CancellationToken ct)
    {
        var subs = await _maxio.ListSubscriptionsAsync(customer.Id!.Value, ct);
        return subs.Where(s => string.Equals(s.Product?.ProductFamily?.Handle, _maxio.FamilyHandle, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    // a subscriptionId must be one of the caller's own; foreign and unknown ids look identical
    private async Task RequireOwnedAsync(ApplicationUser user, int subscriptionId, CancellationToken ct)
    {
        var customer = await _maxio.FindCustomerAsync(ReferenceFor(user), ct);
        var owned = customer is null ? [] : await OwnSubscriptionsAsync(customer, ct);
        if (!owned.Any(s => s.Id == subscriptionId))
            throw new SubscriptionException(404, "Subscription not found.");
    }

    private static bool IsEnded(Subscription s) =>
        s.State is { } st && (st == SubscriptionState.Canceled || st == SubscriptionState.Expired || st == SubscriptionState.FailedToCreate);

    private static bool IsLive(Subscription s) => !IsEnded(s);

    private static PlanDto ToDto(Product p) => new()
    {
        Handle = p.Handle ?? "",
        Name = p.Name,
        Description = p.Description,
        PriceInCents = p.PriceInCents,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
    };

    private static SubscriptionDto ToDto(Subscription s) => new()
    {
        Id = s.Id ?? 0,
        State = s.State?.Value,
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents,
        Interval = s.Product?.Interval,
        IntervalUnit = s.Product?.IntervalUnit?.Value,
        NextBillingAt = IsEnded(s) ? null : s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt,
    };

    /// <summary>
    /// One home for the whole-chain budget. Reads also stop when the caller disconnects; writes run on the budget
    /// alone so a hang-up never cuts one the provider may be carrying out (a repeat then finds the record).
    /// </summary>
    private async Task<T> Bounded<T>(bool write, Func<CancellationToken, Task<T>> call, CancellationToken requestAborted)
    {
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await call(cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !requestAborted.IsCancellationRequested)
        {
            throw new SubscriptionException(504, "The billing provider did not answer in time; repeat the request to settle it.", write);
        }
    }
}

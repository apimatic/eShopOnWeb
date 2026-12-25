using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscribeRequest(string? ProductHandle);
public sealed record SubscriptionPlan(string ProductHandle, string Name, long PriceInCents, string Currency,
    int Interval, string IntervalUnit);
public sealed record SubscriptionPlans(IReadOnlyList<SubscriptionPlan> Items, bool IsComplete);
public sealed record SubscriptionView(int Id, string? ProductHandle, string? PlanName, long? PriceInCents,
    string? Currency, string? State, DateTimeOffset? NextBillingDate);
public sealed record MySubscriptions(IReadOnlyList<SubscriptionView> Items, IReadOnlyList<string> PendingProductHandles,
    bool CustomerPending);
public sealed record PendingSubscription(string Status, string ProductHandle);

internal sealed class BillingFailure(int status, bool definitiveRefusal = false) : Exception
{
    public int Status { get; } = status;
    public bool DefinitiveRefusal { get; } = definitiveRefusal;
    public static BillingFailure Unavailable() => new(502);
}

internal sealed class SubscriptionBilling(MaxioBillingGateway gateway, BillingClaimStore claims,
    BillingConfiguration settings, IHostApplicationLifetime lifetime, ILogger<SubscriptionBilling> logger)
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);
    private sealed record Confirmed<T>(int Id, T Value);
    internal sealed record Enrollment(SubscriptionView? Subscription, bool Created);

    public Task<SubscriptionPlans> ListPlansAsync(CancellationToken ct) =>
        WithinBudgetAsync(async token => (await gateway.ReadCatalogAsync(token)).Plans, ct);

    public Task<MySubscriptions> ListMineAsync(string userId, CancellationToken ct) => WithinBudgetAsync(async token =>
    {
        var owner = OwnerScope(userId);
        var customerReference = CustomerReference(owner);
        var customerId = await gateway.FindCustomerAsync(customerReference, token);
        var pending = await claims.PendingAsync(owner, token);
        if (customerId is null)
            return new MySubscriptions([], pending.Select(p => p.PlanHandle).OfType<string>().ToArray(),
                pending.Any(p => p.PlanHandle is null));

        var subscriptions = await gateway.ListSubscriptionsAsync(customerId.Value, token);
        foreach (var claim in pending)
        {
            if (claim.PlanHandle is null)
            {
                await claims.CompleteAsync(claim.Reference, customerId.Value, token);
                continue;
            }
            var match = MatchSubscription(subscriptions, claim.Reference, customerId.Value, claim.PlanHandle);
            if (match is not null) await claims.CompleteAsync(claim.Reference, match.Id!.Value, token);
        }
        pending = await claims.PendingAsync(owner, token);
        return new MySubscriptions(subscriptions.Select(MaxioBillingGateway.ToView).ToArray(),
            pending.Select(p => p.PlanHandle).OfType<string>().ToArray(), false);
    }, ct);

    public async Task<Enrollment> SubscribeAsync(ApplicationUser user, string handle, CancellationToken requestAborted)
    {
        using var recovery = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
        recovery.CancelAfter(Budget);
        using var foreground = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, recovery.Token);
        foreground.CancelAfter(TimeSpan.FromSeconds(14));
        try
        {
            var collection = await ResolveOfferedPlanAsync(handle, foreground.Token);
            var owner = OwnerScope(user.Id);
            var customerReference = CustomerReference(owner);
            var customer = await ConfirmOrCreateAsync(customerReference, owner, null,
                async token => await gateway.FindCustomerAsync(customerReference, token) is int id ? new Confirmed<int>(id, id) : null,
                async token =>
                {
                    var id = await gateway.CreateCustomerAsync(customerReference, user.Email!, token);
                    return new Confirmed<int>(id, id);
                }, foreground.Token, recovery.Token);
            if (customer.Confirmation is null || foreground.IsCancellationRequested) return new Enrollment(null, false);

            var customerId = customer.Confirmation.Id;
            var subscriptionReference = "eshop-sub-v1-" + ReferenceHash(owner, handle);
            var enrollment = await ConfirmOrCreateAsync(subscriptionReference, owner, handle,
                async token => AsConfirmation(await gateway.FindSubscriptionAsync(subscriptionReference, customerId, handle, token)),
                async token =>
                {
                    var created = await gateway.CreateSubscriptionAsync(subscriptionReference, customerId, handle, collection, token);
                    return new Confirmed<Subscription>(created.Id!.Value, created);
                },
                foreground.Token, recovery.Token,
                async token => AsConfirmation(MatchSubscription(await gateway.ListSubscriptionsAsync(customerId, token),
                    subscriptionReference, customerId, handle)));
            return new Enrollment(enrollment.Confirmation is { Value: var subscription } ? MaxioBillingGateway.ToView(subscription) : null,
                enrollment.Created);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new BillingFailure(503);
        }
    }

    private async Task<CollectionMethod> ResolveOfferedPlanAsync(string handle, CancellationToken ct)
    {
        var (plans, collection) = await gateway.ReadCatalogAsync(ct);
        if (!plans.IsComplete) throw new BillingFailure(503);
        if (!plans.Items.Any(plan => plan.ProductHandle == handle)) throw new BillingFailure(422);
        return collection;
    }

    private async Task<(Confirmed<T>? Confirmation, bool Created)> ConfirmOrCreateAsync<T>(string reference,
        string ownerScope, string? handle, Func<CancellationToken, Task<Confirmed<T>?>> find,
        Func<CancellationToken, Task<Confirmed<T>>> create, CancellationToken foreground, CancellationToken recovery,
        Func<CancellationToken, Task<Confirmed<T>?>>? fallback = null)
    {
        // An existing provider record is authoritative, including after a process restart.
        var existing = await find(foreground);
        if (existing is not null)
        {
            await claims.CompleteAsync(reference, existing.Id, foreground);
            return (existing, false);
        }

        var claim = await claims.TryClaimAsync(reference, ownerScope, handle, foreground);
        if (claim is null)
            return (await ReconcileAsync(reference, find, fallback, recovery), false);

        if (foreground.IsCancellationRequested)
        {
            await claims.ReleaseAsync(claim, recovery);
            foreground.ThrowIfCancellationRequested();
        }

        Confirmed<T> created;
        try { created = await create(foreground); }
        catch (Exception ex) when (ex is BillingFailure or OperationCanceledException)
        {
            var confirmed = await ReconcileAsync(reference, find, fallback, recovery);
            if (confirmed is not null) return (confirmed, false);
            if (ex is BillingFailure { DefinitiveRefusal: true })
            {
                await claims.ReleaseAsync(claim, recovery);
                throw;
            }
            logger.LogWarning("Billing write pending confirmation. Claim {Claim}, trace {TraceId}.", reference, Activity.Current?.TraceId);
            return (null, false);
        }
        await claims.CompleteAsync(reference, created.Id, recovery);
        logger.LogInformation("Billing write confirmed. Claim {Claim}, trace {TraceId}.", reference, Activity.Current?.TraceId);
        return (created, true);
    }

    private async Task<Confirmed<T>?> ReconcileAsync<T>(string reference, Func<CancellationToken, Task<Confirmed<T>?>> find,
        Func<CancellationToken, Task<Confirmed<T>?>>? fallback, CancellationToken ct)
    {
        var found = await ReadForReconciliationAsync(find, ct);
        if (found is null && fallback is not null) found = await ReadForReconciliationAsync(fallback, ct);
        if (found is not null) await claims.CompleteAsync(reference, found.Id, ct);
        return found;
    }

    private static async Task<Confirmed<T>?> ReadForReconciliationAsync<T>(Func<CancellationToken, Task<Confirmed<T>?>> read,
        CancellationToken ct)
    {
        try { return ct.IsCancellationRequested ? null : await read(ct); }
        catch (Exception ex) when (ex is BillingFailure or OperationCanceledException) { return null; }
    }

    private static Subscription? MatchSubscription(IEnumerable<Subscription> subscriptions, string reference, int customerId, string handle)
    {
        var matches = subscriptions.Where(s => s.Reference == reference && s.Customer?.Id == customerId &&
            s.Product?.Handle == handle).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private static Confirmed<Subscription>? AsConfirmation(Subscription? subscription) =>
        subscription is null ? null : new Confirmed<Subscription>(subscription.Id!.Value, subscription);

    private string OwnerScope(string userId) => ReferenceHash(settings.Subdomain.ToLowerInvariant(), userId);
    private static string CustomerReference(string owner) => "eshop-cust-v1-" + owner;
    private static string ReferenceHash(params string[] parts) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts))).ToLowerInvariant();

    private async Task<T> WithinBudgetAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.ApplicationStopping);
        deadline.CancelAfter(Budget);
        try { return await work(deadline.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new BillingFailure(503); }
    }
}

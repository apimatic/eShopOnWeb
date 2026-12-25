using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class SubscriptionBilling(MaxioBillingGateway gateway, CatalogContext db, ILogger<SubscriptionBilling> logger)
{
    private static string Hash(params string[] values) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(values))).ToLowerInvariant();
    private static string CustomerRef(string userId) => "eshop-c-v1-" + Hash(userId);
    private static string SubscriptionPrefix(string customerRef) => "eshop-s-v1-" + customerRef.Substring(customerRef.Length - 64, 32) + "-";

    public async Task<SubscriptionPlanList> ListPlansAsync(CancellationToken ct)
    {
        var (_, currency, _) = await gateway.VerifySiteAsync(ct);
        return await gateway.ListPlansAsync(currency, ct);
    }

    public async Task<(SubscriptionDetails? Details, SubscriptionPending? Pending, bool Created)> SubscribeAsync(
        string userId, string? email, SubscribeRequest request, CancellationToken ct)
    {
        var (site, currency, collection) = await gateway.VerifySiteAsync(ct);
        if (collection is null)
            throw new BillingException(503, "Billing collection mode is unavailable.");
        var offers = await gateway.ListPlansAsync(currency, ct);
        if (offers.IsPartial)
            throw new BillingException(503, "The complete plan catalog is temporarily unavailable.");
        var offer = offers.Plans.SingleOrDefault(p => p.PlanHandle == request.PlanHandle)
            ?? throw new BillingException(422, "That plan is not available for signup.");
        if (string.IsNullOrWhiteSpace(email))
            throw new BillingException(422, "Add an email address to your account before subscribing.");

        var customerRef = CustomerRef(userId);
        var customer = await EnsureAsync(NewClaim(site, customerRef, customerRef, null),
            (token) => gateway.FindCustomerAsync(customerRef, token),
            (token) => gateway.CreateCustomerAsync(customerRef, email, request.FirstName?.Trim() ?? "eShop",
                request.LastName?.Trim() ?? "Shopper", token), c => c.Id!.Value, "CreateCustomer", ct);
        if (customer.Resource is null)
            return (null, new(offer.PlanHandle, "customer"), false);

        var owner = customer.Resource;
        var reference = SubscriptionPrefix(customerRef) + Hash(gateway.Family, offer.PlanHandle);
        var subscription = await EnsureAsync(NewClaim(site, customerRef, reference, offer.PlanHandle),
            token => gateway.FindSubscriptionAsync(reference, offer.PlanHandle, owner, token),
            token => gateway.CreateSubscriptionAsync(reference, offer.PlanHandle, owner, collection, token),
            s => s.Id!.Value, "CreateSubscription", ct);
        return subscription.Resource is { } s
            ? (MaxioBillingGateway.ToDetails(s), null, subscription.Created)
            : (null, new(offer.PlanHandle, "subscription"), false);
    }

    public async Task<SubscriptionAccount> ListAccountAsync(string userId, CancellationToken ct)
    {
        var (site, _, _) = await gateway.VerifySiteAsync(ct);
        var customerRef = CustomerRef(userId);
        var owner = await gateway.FindCustomerAsync(customerRef, ct);
        var rows = owner is null ? Array.Empty<Subscription>() : await gateway.ListSubscriptionsAsync(owner, ct);
        var visible = rows.Where(s => s.Id is > 0 && s.Reference?.StartsWith(SubscriptionPrefix(customerRef), StringComparison.Ordinal) == true
            && MaxioBillingGateway.IsOwned(s, owner!, scoped: true)).DistinctBy(s => s.Id).ToArray();
        var visibleReferences = visible.Select(s => s.Reference).ToHashSet(StringComparer.Ordinal);
        var pending = await db.BillingWriteClaims.AsNoTracking().Where(x => x.Site == site && x.CustomerReference == customerRef
            && x.ProviderId == null && x.PlanHandle != null).Select(x => new { x.Reference, x.PlanHandle }).ToListAsync(ct);
        return new(visible.Select(MaxioBillingGateway.ToDetails).ToArray(), pending
            .Where(x => !visibleReferences.Contains(x.Reference)).Select(x => x.PlanHandle!).Distinct().ToArray());
    }

    private static BillingWriteClaim NewClaim(string site, string owner, string reference, string? plan) => new()
    {
        Key = Hash(site, reference), Site = site, CustomerReference = owner, Reference = reference, PlanHandle = plan,
        NextCheckAt = DateTimeOffset.UtcNow.AddMinutes(1)
    };

    private async Task<(T? Resource, bool Created)> EnsureAsync<T>(BillingWriteClaim claim,
        Func<CancellationToken, Task<T?>> find, Func<CancellationToken, Task<T>> create, Func<T, int> id,
        string operation, CancellationToken ct) where T : class
    {
        var existing = await find(ct);
        if (existing is not null)
            return (existing, false);
        if (!await TryClaimAsync(claim, ct))
            return (null, false);

        T created;
        try { created = await create(ct); }
        catch (SdkException ex)
        {
            var failure = gateway.Translate(ex, operation);
            // Never infer absence from an unreadable response or a lost connection.
            var status = ex is ApiException response ? (int)response.StatusCode : (int?)null;
            var recovered = await RecheckAsync(find, ct);
            if (recovered.Resource is not null)
            {
                await ConfirmAsync(claim, id(recovered.Resource), ct);
                return (recovered.Resource, false);
            }
            if (recovered.ReadSucceeded && (status is 400 or 401 or 403 or 404 ||
                (status == 422 && ex is not ResponseDeserializationException)))
            {
                db.BillingWriteClaims.Remove(claim);
                await db.SaveChangesAsync(ct);
                throw failure;
            }
            return (null, false);
        }
        catch (BillingException)
        {
            var recovered = await RecheckAsync(find, ct);
            if (recovered.Resource is null)
                return (null, false);
            await ConfirmAsync(claim, id(recovered.Resource), ct);
            return (recovered.Resource, false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The committed claim survives cancellation and will be reconciled by the worker.
            return (null, false);
        }
        await ConfirmAsync(claim, id(created), ct);
        return (created, true);
    }

    private async Task<(T? Resource, bool ReadSucceeded)> RecheckAsync<T>(Func<CancellationToken, Task<T?>> find, CancellationToken ct) where T : class
    {
        try { return (await find(ct), true); }
        catch (BillingException) { return (null, false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return (null, false); }
    }

    private async Task<bool> TryClaimAsync(BillingWriteClaim claim, CancellationToken ct)
    {
        db.BillingWriteClaims.Add(claim);
        try { await db.SaveChangesAsync(ct); return true; }
        catch (Exception ex) when ((db.Database.IsInMemory() && ex is ArgumentException) ||
            (ex is DbUpdateException { InnerException: SqlException { Number: 2601 or 2627 } }))
        {
            db.Entry(claim).State = EntityState.Detached;
            if (await db.BillingWriteClaims.AsNoTracking().AnyAsync(x => x.Key == claim.Key, ct))
                return false;
            throw;
        }
    }

    private async Task ConfirmAsync(BillingWriteClaim claim, int id, CancellationToken ct)
    {
        claim.ProviderId = id;
        claim.NextCheckAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    public async Task ReconcileAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (!await db.BillingWriteClaims.AnyAsync(x => x.ProviderId == null && x.NextCheckAt <= now, ct))
            return;
        var (site, _, _) = await gateway.VerifySiteAsync(ct);
        var claims = await db.BillingWriteClaims.Where(x => x.Site == site && x.ProviderId == null && x.NextCheckAt <= now)
            .OrderBy(x => x.NextCheckAt).Take(10).ToListAsync(ct);
        foreach (var claim in claims)
        {
            // Move the row behind others even when provider reads fail or consume the run budget.
            claim.NextCheckAt = now.AddMinutes(5);
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateConcurrencyException) { db.Entry(claim).State = EntityState.Detached; continue; }
            try
            {
                var owner = await gateway.FindCustomerAsync(claim.CustomerReference, ct);
                var id = claim.PlanHandle is null ? owner?.Id : owner is null ? null :
                    (await gateway.FindSubscriptionAsync(claim.Reference, claim.PlanHandle, owner, ct))?.Id;
                if (id is not null)
                    await ConfirmAsync(claim, id.Value, ct);
                else
                    logger.LogWarning("A billing write remains unconfirmed and will not be resent.");
            }
            catch (BillingException) { logger.LogWarning("An unresolved billing write could not be checked."); }
            catch (DbUpdateConcurrencyException) { db.Entry(claim).State = EntityState.Detached; }
        }
    }
}

internal sealed class BillingReconciler(IServiceScopeFactory scopes, ILogger<BillingReconciler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            using var scope = scopes.CreateScope();
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            budget.CancelAfter(TimeSpan.FromSeconds(15));
            try { await scope.ServiceProvider.GetRequiredService<SubscriptionBilling>().ReconcileAsync(budget.Token); }
            catch (OperationCanceledException) when (budget.IsCancellationRequested) { }
            catch (Exception ex) { logger.LogWarning("Billing recovery run could not complete ({Failure}).", ex.GetType().Name); }
        }
    }
}

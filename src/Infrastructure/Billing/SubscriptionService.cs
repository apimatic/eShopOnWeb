using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed class SubscriptionService(MaxioGateway gateway, MaxioSettings settings,
    DbContextOptions<CatalogContext> dbOptions, ILogger<SubscriptionService> logger) : ISubscriptionService
{
    private readonly string _site = Digest(settings.BaseUrl ?? settings.Subdomain.ToLowerInvariant());

    private static string Digest(params string[] parts) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts)));

    private BillingClaim CustomerKey(string userId)
    {
        var reference = "eshop-c1-" + Digest(userId);
        return new() { Site = _site, Reference = reference, CustomerReference = reference };
    }

    public Task<IReadOnlyList<SubscriptionPlan>> GetAvailablePlansAsync(CancellationToken ct) =>
        gateway.GetAvailablePlansAsync(ct);

    public async Task<SubscriptionDetails> SubscribeAsync(string userId, string email, string productHandle, CancellationToken ct)
    {
        var plans = await GetAvailablePlansAsync(ct);
        var plan = plans.SingleOrDefault(p => p.ProductHandle == productHandle)
            ?? throw new BillingException(BillingFailure.PlanUnavailable);

        var customer = CustomerKey(userId);
        var owner = await EnsureAsync(customer, gateway.FindCustomerAsync,
            (key, token) => gateway.CreateCustomerAsync(key, email, token), c => c.Id!.Value, ct);
        var enrollment = new BillingClaim
        {
            Site = _site, CustomerId = owner.Id, CustomerReference = customer.Reference,
            Reference = "eshop-s1-" + Digest(userId, settings.ProductFamilyHandle, plan.ProductHandle),
            ProductHandle = plan.ProductHandle
        };
        return await EnsureAsync(enrollment, gateway.FindSubscriptionAsync,
            gateway.CreateSubscriptionAsync, s => s.Id, ct);
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> GetSubscriptionsAsync(string userId, CancellationToken ct)
    {
        var key = CustomerKey(userId);
        var owner = await gateway.FindCustomerAsync(key, ct);
        using var db = new CatalogContext(dbOptions);
        var claims = await db.BillingClaims.AsNoTracking().Where(c => c.Site == _site && c.CustomerReference == key.Reference)
            .ToListAsync(ct);
        if (claims.Any(c => c.ProviderId == null)) throw Pending();
        if (claims.Any(c => (c.CustomerId ?? c.ProviderId) != owner?.Id))
            throw new BillingException(BillingFailure.InvalidResponse);
        return owner == null ? [] : await gateway.ListSubscriptionsAsync(owner, ct);
    }

    // Never hold a transaction across the network. Only the winner of a committed PK insert can POST.
    private async Task<T> EnsureAsync<T>(BillingClaim key, Func<BillingClaim, CancellationToken, Task<T?>> lookup,
        Func<BillingClaim, CancellationToken, Task<T>> create, Func<T, int> id, CancellationToken ct) where T : class
    {
        using var db = new CatalogContext(dbOptions);
        var claim = await db.BillingClaims.FindAsync([_site, key.Reference], ct);
        if (claim == null)
        {
            var found = await lookup(key, ct);
            if (found != null) key.ProviderId = id(found);
            if (await TryClaimAsync(key, ct))
            {
                if (found != null) return found;
                db.Attach(key);
                return await CreateOrReconcileAsync(db, key, lookup, create, id, ct);
            }
            claim = await db.BillingClaims.FindAsync([_site, key.Reference], ct) ?? throw Pending();
        }

        // Recover a stale claim on demand too, without waiting for the scheduled sweep.
        if (claim.ProviderId == null && claim.CheckedAt < DateTime.UtcNow.AddMinutes(-1))
        {
            var recovered = await lookup(key, ct) ?? throw Pending();
            claim.ProviderId = id(recovered);
            await db.SaveChangesAsync(ct);
            return recovered;
        }

        // A provider lookup can show a temporary subscription while the winning POST is still
        // processing. Wait for its committed result instead of confirming that intermediate state.
        for (var i = 0; i < 40 && claim.ProviderId == null; i++)
        {
            await Task.Delay(100, ct);
            await db.Entry(claim).ReloadAsync(ct);
            if (db.Entry(claim).State == EntityState.Detached) throw new BillingException(BillingFailure.Rejected);
        }
        if (claim.ProviderId == null) throw Pending();
        var current = await lookup(key, ct) ?? throw new BillingException(BillingFailure.InvalidResponse);
        if (id(current) != claim.ProviderId) throw new BillingException(BillingFailure.InvalidResponse);
        return current;
    }

    private async Task<bool> TryClaimAsync(BillingClaim key, CancellationToken ct)
    {
        using var db = new CatalogContext(dbOptions);
        db.BillingClaims.Add(key);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception e) when (e is DbUpdateException || (db.Database.IsInMemory() && e is ArgumentException))
        {
            using var check = new CatalogContext(dbOptions);
            if (!await check.BillingClaims.AnyAsync(c => c.Site == _site && c.Reference == key.Reference, ct)) throw;
            logger.LogWarning("Concurrent billing request; reusing the existing claim");
            return false;
        }
    }

    private static async Task<T> CreateOrReconcileAsync<T>(CatalogContext db, BillingClaim key,
        Func<BillingClaim, CancellationToken, Task<T?>> lookup, Func<BillingClaim, CancellationToken, Task<T>> create,
        Func<T, int> id, CancellationToken ct) where T : class
    {
        T? result;
        using var recovery = new CancellationTokenSource();
        try
        {
            result = await create(key, ct);
        }
        catch (Exception e) when (e is BillingException or OperationCanceledException)
        {
            // Even a disconnected caller can have a successful write. Never resend it here.
            recovery.CancelAfter(TimeSpan.FromSeconds(5));
            ct = recovery.Token;
            try { result = await lookup(key, ct); }
            catch (Exception readError) when (readError is BillingException or OperationCanceledException)
            {
                throw Pending();
            }
            if (result == null)
            {
                if (e is not BillingException { Refused: true }) throw Pending();
                db.Remove(key);
                await db.SaveChangesAsync(ct);
                throw;
            }
        }

        key.ProviderId = id(result);
        try { await db.SaveChangesAsync(ct); }
        catch (Exception e) when (e is DbUpdateException or OperationCanceledException) { throw Pending(); }
        return result;
    }

    private static BillingException Pending() => new(BillingFailure.Pending);

    internal async Task ReconcileAsync(CancellationToken ct)
    {
        using var db = new CatalogContext(dbOptions);
        var threshold = DateTime.UtcNow.AddMinutes(-1);
        var pending = await db.BillingClaims.Where(c => c.Site == _site && c.ProviderId == null && c.CheckedAt < threshold)
            .OrderBy(c => c.CheckedAt).Take(20).ToListAsync(ct);
        foreach (var claim in pending)
        {
            claim.CheckedAt = DateTime.UtcNow;
            try
            {
                claim.ProviderId = claim.CustomerId == null
                    ? (await gateway.FindCustomerAsync(claim, ct))?.Id
                    : (await gateway.FindSubscriptionAsync(claim, ct))?.Id;
            }
            catch (BillingException) { /* Leave it pending for the next sweep. */ }
            if (claim.ProviderId == null) logger.LogWarning("Billing write remains unconfirmed");
            await db.SaveChangesAsync(ct);
        }
    }
}

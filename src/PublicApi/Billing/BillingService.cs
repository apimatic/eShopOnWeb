using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class BillingService(MaxioGateway gateway, CatalogContext db, UserManager<ApplicationUser> users,
    ILogger<BillingService> log)
{
    public Task<IReadOnlyList<Plan>> PlansAsync(CancellationToken ct) => gateway.PlansAsync(ct);

    public async Task<IReadOnlyList<Enrollment>> MineAsync(ClaimsPrincipal principal, CancellationToken ct)
    {
        var user = await ShopperAsync(principal);
        var customer = await gateway.FindCustomerAsync(CustomerReference(user.Id), ct);
        return customer == null ? [] : await gateway.ListAsync(customer.Id, ct);
    }

    public async Task<Enrollment> SubscribeAsync(ClaimsPrincipal principal, string? productHandle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(productHandle)) throw new BillingProblem(400, "A productHandle is required.");
        var user = await ShopperAsync(principal);
        var plan = (await PlansAsync(ct)).FirstOrDefault(p => p.ProductHandle == productHandle)
            ?? throw new BillingProblem(400, "Choose a plan from the current subscription catalog.");

        var customer = new BillingClaim { Reference = CustomerReference(user.Id), UserId = user.Id };
        var account = await EnsureAsync(customer,
            () => gateway.FindCustomerAsync(customer.Reference, ct),
            () => gateway.CreateCustomerAsync(customer.Reference, user.Email!, ct),
            value => value.Id, ct);

        var subscription = new BillingClaim
        {
            Reference = "eshop-sub-" + Digest(customer.Reference + ":" + plan.ProductHandle),
            UserId = user.Id, CustomerId = account.Id, ProductHandle = plan.ProductHandle
        };
        return await EnsureAsync(subscription,
            () => gateway.FindSubscriptionAsync(subscription, ct),
            () => gateway.CreateSubscriptionAsync(subscription, ct),
            value => value.Id, ct);
    }

    private async Task<ApplicationUser> ShopperAsync(ClaimsPrincipal principal)
    {
        var user = await users.GetUserAsync(principal);
        if (user == null) throw new BillingProblem(401, "Sign in again to manage subscriptions.");
        if (string.IsNullOrWhiteSpace(user.Email)) throw new BillingProblem(422, "A billing email is required.");
        return user;
    }

    private static string CustomerReference(string id) => "eshop-user-" + Digest(id);
    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private async Task<T> EnsureAsync<T>(BillingClaim claim, Func<Task<T?>> lookup, Func<Task<T>> create,
        Func<T, int> getId, CancellationToken ct) where T : class
    {
        var existing = await lookup();
        if (existing is not null)
        {
            var pending = await db.BillingClaims.FindAsync([claim.Reference], ct);
            if (pending is { ProviderId: null }) await CompleteAsync(pending, getId(existing), ct);
            log.LogInformation("Reusing existing billing {Kind}", Kind(claim));
            return existing;
        }

        if (!await TryClaimAsync(claim, ct))
        {
            // Allow the winner of a simultaneous click to commit. Never take over its POST.
            for (var i = 0; i < 20; i++)
            {
                if (await db.BillingClaims.AnyAsync(c => c.Reference == claim.Reference && c.ProviderId != null, ct)) break;
                await Task.Delay(100, ct);
            }
            return await lookup() ?? throw Pending();
        }

        T result;
        try
        {
            result = await create();
        }
        catch (ApiException ex) when ((int)ex.StatusCode is >= 400 and < 500 and not 408)
        {
            db.BillingClaims.Remove(claim);
            await db.SaveChangesAsync(ct);
            throw;
        }
        catch (Exception ex) when (ex is SdkException or BillingProblem)
        {
            // Even a malformed 2xx can represent a billable signup. The committed
            // claim remains pending for the sweep if this read also fails or misses.
            log.LogWarning("Unconfirmed billing {Kind} ({Failure}, {Status}); reconciling by reference",
                Kind(claim), ex.GetType().Name, (ex as ApiException)?.StatusCode);
            result = await lookup() ?? throw Pending();
        }
        await CompleteAsync(claim, getId(result), ct);
        return result;
    }

    private async Task<bool> TryClaimAsync(BillingClaim claim, CancellationToken ct)
    {
        claim.NextCheckAt = DateTimeOffset.UtcNow.AddMinutes(1);
        db.BillingClaims.Add(claim);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException || (db.Database.IsInMemory() && ex is ArgumentException))
        {
            db.Entry(claim).State = EntityState.Detached;
            if (!await db.BillingClaims.AnyAsync(c => c.Reference == claim.Reference, ct)) throw;
            return false;
        }
    }

    private async Task CompleteAsync(BillingClaim claim, int id, CancellationToken ct)
    {
        claim.ProviderId = id;
        claim.NextCheckAt = null;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another request or the sweep may have confirmed this same write first.
            db.Entry(claim).State = EntityState.Detached;
            if (!await db.BillingClaims.AnyAsync(c => c.Reference == claim.Reference && c.ProviderId == id, ct)) throw;
        }
        log.LogInformation("Confirmed billing {Kind}", Kind(claim));
    }

    public async Task ReconcileAsync(CancellationToken ct)
    {
        var pending = await db.BillingClaims.Where(c => c.NextCheckAt <= DateTimeOffset.UtcNow)
            .OrderBy(c => c.NextCheckAt).Take(10).ToListAsync(ct);
        foreach (var claim in pending)
        {
            claim.NextCheckAt = DateTimeOffset.UtcNow.AddMinutes(5);
            await db.SaveChangesAsync(ct);
            var id = claim.ProductHandle == null ? (await gateway.FindCustomerAsync(claim.Reference, ct))?.Id
                : (await gateway.FindSubscriptionAsync(claim, ct))?.Id;
            if (id.HasValue)
            {
                await CompleteAsync(claim, id.Value, ct);
            }
            else if (claim.CreatedAt < DateTimeOffset.UtcNow.AddDays(-1))
            {
                // Only an explicit not-found after the grace period permits a new
                // shopper-initiated attempt. A failed lookup never releases a claim.
                db.BillingClaims.Remove(claim);
                await db.SaveChangesAsync(ct);
                log.LogWarning("Released stale billing {Kind} after confirmed absence", Kind(claim));
            }
            else log.LogWarning("Billing {Kind} still awaiting provider confirmation", Kind(claim));
        }
    }

    private static string Kind(BillingClaim claim) => claim.ProductHandle == null ? "customer" : "subscription";
    private static BillingProblem Pending() => new(503, "Billing has not confirmed this request. Check your subscriptions before retrying.");
}

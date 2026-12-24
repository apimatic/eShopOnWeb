using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class BillingPendingException : Exception;
internal sealed class PlanUnavailableException : Exception;

public sealed class SubscriptionService(MaxioGateway gateway, AppIdentityDbContext db,
    IOptions<MaxioSettings> settings, ILogger<SubscriptionService> logger)
{
    public Task<List<SubscriptionPlan>> ListPlansAsync(CancellationToken ct) => gateway.ListPlansAsync(ct);

    public async Task<AccountSubscription> SubscribeAsync(ApplicationUser user, string handle, CancellationToken ct)
    {
        var plans = await ListPlansAsync(ct);
        if (!plans.Any(plan => plan.Handle == handle)) throw new PlanUnavailableException();

        var customer = await EnsureCustomerAsync(user, ct);
        var reference = SubscriptionReference(user.Id, handle);
        async Task<AccountSubscription?> FindAsync()
        {
            var subscriptions = await gateway.ListSubscriptionsAsync(customer.Id, ct);
            return subscriptions.FirstOrDefault(s => s.Plan.Handle == handle && s.Reference == reference)
                ?? subscriptions.FirstOrDefault(s => s.Plan.Handle == handle);
        }

        var result = await GetOrCreateAsync(reference, FindAsync,
            () => gateway.CreateSubscriptionAsync(customer.Id, handle, reference, ct), s => s.Id, ct);

        // A concurrent lookup can see the enrollment before Maxio sets its first assessment.
        if (result.State == "pending" && result.NextBillingDate == null)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(300), ct);
            try
            {
                var refreshed = await FindAsync();
                if (refreshed?.Id == result.Id) return refreshed;
            }
            catch (SdkException)
            {
                logger.LogWarning("Could not refresh pending subscription; returning last confirmed state");
            }
        }
        return result;
    }

    public async Task<List<AccountSubscription>> MySubscriptionsAsync(ApplicationUser user, CancellationToken ct)
    {
        var reference = CustomerReference(user.Id);
        var customer = await gateway.FindCustomerAsync(reference, ct);
        if (customer == null) return [];

        var subscriptions = await gateway.ListSubscriptionsAsync(customer.Id, ct);
        // Account reads can also settle a create whose caller disconnected before confirmation.
        var confirmed = new Dictionary<string, int> { [ClaimKey(reference)] = customer.Id };
        foreach (var item in subscriptions)
            confirmed[ClaimKey(SubscriptionReference(user.Id, item.Plan.Handle))] = item.Id;
        var keys = confirmed.Keys.ToArray();
        var pending = await db.BillingClaims.Where(x => x.ProviderId == null && keys.Contains(x.Key)).ToListAsync(ct);
        foreach (var claim in pending) claim.ProviderId = confirmed[claim.Key];
        if (pending.Count > 0) await db.SaveChangesAsync(ct);
        return subscriptions;
    }

    private Task<BillingCustomer> EnsureCustomerAsync(ApplicationUser user, CancellationToken ct)
    {
        var reference = CustomerReference(user.Id);
        return GetOrCreateAsync(reference, () => gateway.FindCustomerAsync(reference, ct),
            () => gateway.CreateCustomerAsync(reference, user.Email!, ct), c => c.Id, ct);
    }

    private async Task<T> GetOrCreateAsync<T>(string reference, Func<Task<T?>> read, Func<Task<T>> create,
        Func<T, int> id, CancellationToken ct) where T : class
    {
        var key = ClaimKey(reference);
        var existing = await read();
        if (existing != null)
        {
            var pending = await db.BillingClaims.FindAsync([key], ct);
            if (pending is { ProviderId: null }) await ConfirmAsync(pending, id(existing), ct);
            return existing;
        }

        var claim = await TryClaimAsync(key, ct);
        if (claim == null)
        {
            // A racing POST may still be at the provider. Never issue another create.
            return await read() ?? throw new BillingPendingException();
        }

        T result;
        try
        {
            result = await create();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Retain the pending claim: the deadline can expire after a write was sent.
            throw new BillingPendingException();
        }
        catch (ApiException ex) when ((int)ex.StatusCode is >= 400 and < 500 and not 408)
        {
            // A reference conflict may mean the same enrollment already exists.
            try
            {
                if ((int)ex.StatusCode is 409 or 422 && await read() is { } match)
                {
                    await ConfirmAsync(claim, id(match), ct);
                    return match;
                }
            }
            finally
            {
                if (claim.ProviderId == null)
                {
                    db.BillingClaims.Remove(claim);
                    await db.SaveChangesAsync(ct);
                }
            }
            throw;
        }
        catch (Exception ex) when (ex is SdkConnectionException or ApiException or InvalidBillingResponseException)
        {
            logger.LogWarning("Uncertain billing write for {Resource}; reconciling", typeof(T).Name);
            // A timeout or malformed success does not mean the write failed.
            try
            {
                result = await read() ?? throw new BillingPendingException();
            }
            catch (Exception failure) when (failure is SdkException or InvalidBillingResponseException)
            {
                throw new BillingPendingException();
            }
        }
        await ConfirmAsync(claim, id(result), ct);
        return result;
    }

    private async Task<BillingClaim?> TryClaimAsync(string key, CancellationToken ct)
    {
        var claim = new BillingClaim { Key = key };
        db.BillingClaims.Add(claim);
        try
        {
            await db.SaveChangesAsync(ct);
            return claim;
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            // SQL Server and EF InMemory report duplicate primary keys differently.
            db.Entry(claim).State = EntityState.Detached;
            if (!await db.BillingClaims.AnyAsync(x => x.Key == key, ct)) throw;
            return null;
        }
    }

    private Task ConfirmAsync(BillingClaim claim, int id, CancellationToken ct)
    {
        claim.ProviderId = id;
        return db.SaveChangesAsync(ct);
    }

    private static string CustomerReference(string userId) => $"eshop-{userId}";
    private static string SubscriptionReference(string userId, string handle) => $"eshop-sub-{Hash(userId + ":" + handle)}";
    private string ClaimKey(string reference) => Hash($"{settings.Value.BaseUrl ?? settings.Value.Subdomain}:{reference}");
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

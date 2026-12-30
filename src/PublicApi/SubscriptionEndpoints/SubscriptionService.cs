using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class SubscriptionService(MaxioBilling billing, AppIdentityDbContext db,
    MaxioSettings settings, ILogger<SubscriptionService> logger)
{
    public Task<List<SubscriptionPlan>> GetPlansAsync(CancellationToken ct) => billing.ListPlansAsync(ct);

    public async Task<List<SubscriptionDetails>> GetSubscriptionsAsync(string userId, CancellationToken ct)
    {
        var customer = await billing.FindCustomerAsync(userId, ct);
        return customer == null ? [] : await billing.ListSubscriptionsAsync(customer.Id, ct);
    }

    public async Task<(SubscriptionDetails? Subscription, bool Created)> SubscribeAsync(
        ApplicationUser user, string handle, CancellationToken ct)
    {
        var plans = await billing.ListPlansAsync(ct);
        if (!plans.Any(plan => plan.ProductHandle == handle))
            return (null, false);

        var (customer, _) = await EnsureAsync(user.Id, null,
            () => billing.FindCustomerAsync(user.Id, ct),
            _ => billing.CreateCustomerAsync(user.Id, user.Email!, ct), c => c.Id, ct);

        async Task<SubscriptionDetails?> FindPlanAsync() =>
            (await billing.ListSubscriptionsAsync(customer.Id, ct)).FirstOrDefault(s => s.Plan.ProductHandle == handle);

        var (subscription, created) = await EnsureAsync(user.Id, handle, FindPlanAsync,
            reference => billing.CreateSubscriptionAsync(customer.Id, handle, reference, ct), s => s.Id, ct);

        // A concurrent lookup can see a transient state before the signup response is ready.
        for (var i = 0; i < 3 && subscription.State == SubscriptionState.Pending.Value; i++)
        {
            await Task.Delay(250 << i, ct);
            subscription = await FindPlanAsync() ?? subscription;
        }
        return (subscription, created);
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    // A site prefix lets the recovery job ignore claims from a previous site configuration.
    private readonly string _site = Hash(string.IsNullOrEmpty(settings.BaseUrl)
        ? settings.Subdomain.ToLowerInvariant() : settings.BaseUrl.TrimEnd('/'))[..16];

    private string ClaimId(string userId, string? handle) => _site + Hash($"{userId}\0{handle}")[..48];

    private async Task<(T Result, bool Created)> EnsureAsync<T>(string userId, string? handle,
        Func<Task<T?>> read, Func<string, Task<T>> create, Func<T, int> providerId, CancellationToken ct)
        where T : class
    {
        if (await read() is { } existing)
            return (existing, false);

        var claim = new BillingClaim { Id = ClaimId(userId, handle), UserId = userId, ProductHandle = handle };
        if (!await TryClaimAsync(claim, ct))
        {
            // Another request may still be waiting for the provider to acknowledge its write.
            for (int attempt = 0; attempt < 3; attempt++)
            {
                await Task.Delay(200 << attempt, ct);
                if (await read() is { } winner)
                    return (winner, false);
            }
            throw new BillingPendingException();
        }

        T result;
        var created = false;
        try
        {
            result = await create(claim.Id);
            created = true;
        }
        catch (ApiException ex) when ((int)ex.StatusCode is >= 400 and < 500
                                      && ex.StatusCode != HttpStatusCode.RequestTimeout)
        {
            db.BillingClaims.Remove(claim);
            await db.SaveChangesAsync(ct);
            // A different actor may have won the unique-reference race.
            if ((int)ex.StatusCode is 409 or 422 && await read() is { } winner)
                return (winner, false);
            throw;
        }
        catch (Exception ex) when (ex is SdkException or InvalidBillingResponseException or OperationCanceledException)
        {
            // A lost response can mean the write committed. Never resend it in this request.
            logger.LogWarning("Billing write outcome unknown ({Kind}, {Status}). Reconciling",
                ex.GetType().Name, (ex as ApiException)?.StatusCode);
            try
            {
                result = await read() ?? throw new BillingPendingException();
            }
            catch (Exception failure) when (failure is SdkException or InvalidBillingResponseException)
            {
                throw new BillingPendingException();
            }
        }

        claim.ProviderId = providerId(result);
        await db.SaveChangesAsync(ct);
        return (result, created);
    }

    private async Task<bool> TryClaimAsync(BillingClaim claim, CancellationToken ct)
    {
        db.BillingClaims.Add(claim);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException || (ex is ArgumentException && db.Database.IsInMemory()))
        {
            db.Entry(claim).State = EntityState.Detached;
            // Only a competing insert is a duplicate. Propagate unrelated database failures.
            if (!await db.BillingClaims.AnyAsync(c => c.Id == claim.Id, ct))
                throw;
            return false;
        }
    }

    public async Task ReconcileAsync(CancellationToken ct)
    {
        var cutoff = DateTimeOffset.UtcNow.AddMinutes(-1);
        var pending = await db.BillingClaims
            .Where(c => c.ProviderId == null && c.CreatedAt < cutoff && c.Id.StartsWith(_site))
            .OrderBy(c => c.CreatedAt).Take(20).ToListAsync(ct);
        foreach (var claim in pending)
        {
            try
            {
                var customer = await billing.FindCustomerAsync(claim.UserId, ct);
                claim.ProviderId = claim.ProductHandle == null || customer == null ? customer?.Id :
                    (await billing.ListSubscriptionsAsync(customer.Id, ct))
                    .FirstOrDefault(s => s.Plan.ProductHandle == claim.ProductHandle)?.Id;

                // Release only after a successful read confirms absence beyond the settlement window.
                if (claim.ProviderId == null && claim.CreatedAt < DateTimeOffset.UtcNow.AddMinutes(-15))
                    db.BillingClaims.Remove(claim);

                await db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is SdkException or InvalidBillingResponseException or DbUpdateConcurrencyException)
            {
                db.Entry(claim).State = EntityState.Detached;
                logger.LogWarning("Unable to settle billing claim ({Kind})", ex.GetType().Name);
            }
        }
    }
}

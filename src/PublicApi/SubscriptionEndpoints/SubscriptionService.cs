using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class BillingPendingException : Exception;
internal sealed class UnavailablePlanException : Exception;

public sealed class SubscriptionService(MaxioBilling billing, AppIdentityDbContext db,
    IOptions<MaxioSettings> settings, ILogger<SubscriptionService> logger)
{
    private sealed record Customer(int Id);

    public Task<IReadOnlyList<SubscriptionPlan>> PlansAsync(CancellationToken ct) =>
        billing.ListPlansAsync(ct);

    public async Task<IReadOnlyList<SubscriptionDetails>> AccountAsync(ApplicationUser user, CancellationToken ct)
    {
        var reference = CustomerReference(user);
        var id = await billing.FindCustomerAsync(reference, ct);
        if (id == null)
            return [];

        var subscriptions = await billing.ListSubscriptionsAsync(id.Value, ct);
        var results = new Dictionary<string, int> { [ClaimId(reference)] = id.Value };
        foreach (var item in subscriptions)
            results[ClaimId(SubscriptionReference(user, item.Plan.Handle))] = item.Id;
        await RecordPendingAsync(results, ct);
        return subscriptions;
    }

    public async Task<SubscriptionDetails> SubscribeAsync(ApplicationUser user, string handle, CancellationToken ct)
    {
        var plans = await PlansAsync(ct);
        if (!plans.Any(p => p.Handle == handle))
            throw new UnavailablePlanException();

        var reference = CustomerReference(user);
        var customer = await EnsureAsync(reference,
            async () => await billing.FindCustomerAsync(reference, ct) is int id ? new Customer(id) : null,
            async () => new Customer(await billing.CreateCustomerAsync(reference, user.Email!, ct)),
            c => c.Id, ct);

        var enrollment = SubscriptionReference(user, handle);
        return await EnsureAsync(enrollment,
            async () => (await billing.ListSubscriptionsAsync(customer.Id, ct)).FirstOrDefault(s => s.Plan.Handle == handle),
            () => billing.CreateSubscriptionAsync(customer.Id, handle, enrollment, ct),
            s => s.Id, ct);
    }

    // Provider reads establish current state even if the local database was restored or replaced.
    // The primary key, not the read, serializes competing writes across API instances.
    private async Task<T> EnsureAsync<T>(string reference, Func<Task<T?>> find, Func<Task<T>> create,
        Func<T, int> providerId, CancellationToken ct) where T : class
    {
        var existing = await find();
        if (existing != null)
        {
            await RecordPendingAsync(new() { [ClaimId(reference)] = providerId(existing) }, ct);
            return existing;
        }

        var claim = await TryClaimAsync(reference, ct);
        if (claim == null)
            return await find() ?? throw new BillingPendingException();

        T result;
        try
        {
            result = await create();
        }
        catch (Exception ex) when (IsRefusal(ex))
        {
            db.BillingClaims.Remove(claim);
            await db.SaveChangesAsync(ct);
            // Another instance or an import may already own the unique provider reference.
            if (ex is ApiException { StatusCode: HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity }
                && await find() is T found)
                return found;
            throw;
        }
        catch (Exception ex) when (ex is SdkException or BillingDataException or OperationCanceledException)
        {
            // The provider may have committed. Never release the reservation on an uncertain outcome.
            // If the deadline has elapsed, AccountAsync or a replay will reconcile the pending row.
            logger.LogWarning("Reconciling a {Resource} write after {Failure} (HTTP {Status})",
                typeof(T).Name, ex.GetType().Name, (ex as ApiException)?.StatusCode);
            var recovered = await find();
            if (recovered == null)
            {
                logger.LogError("Could not confirm {Resource} write for billing claim {ClaimId}", typeof(T).Name, claim.Id);
                throw new BillingPendingException();
            }
            result = recovered;
        }

        claim.ProviderId = providerId(result);
        await db.SaveChangesAsync(ct);
        return result;
    }

    private static bool IsRefusal(Exception ex) => ex is AuthSchemeException or
        ApiException { StatusCode: HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or
            HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Conflict or
            HttpStatusCode.UnprocessableEntity or HttpStatusCode.TooManyRequests };

    private async Task<BillingClaim?> TryClaimAsync(string reference, CancellationToken ct)
    {
        var claim = new BillingClaim { Id = ClaimId(reference) };
        db.BillingClaims.Add(claim);
        try
        {
            await db.SaveChangesAsync(ct);
            return claim;
        }
        catch (Exception ex) when (ex is DbUpdateException || ex is ArgumentException && db.Database.IsInMemory())
        {
            // Only treat the failure as a collision if the key actually exists in the store.
            db.Entry(claim).State = EntityState.Detached;
            if (!await db.BillingClaims.AnyAsync(c => c.Id == claim.Id, ct))
                throw;
            return null;
        }
    }

    private async Task RecordPendingAsync(Dictionary<string, int> results, CancellationToken ct)
    {
        var keys = results.Keys.ToArray();
        var pending = await db.BillingClaims.Where(c => c.ProviderId == null && keys.Contains(c.Id)).ToListAsync(ct);
        foreach (var claim in pending)
            claim.ProviderId = results[claim.Id];
        if (pending.Count > 0)
            await db.SaveChangesAsync(ct);
    }

    private string ClaimId(string reference) => Hash(settings.Value.Subdomain + ":" + reference);
    private static string CustomerReference(ApplicationUser user) => "eshop-" + user.Id;
    private static string SubscriptionReference(ApplicationUser user, string handle) =>
        "eshop-sub-" + Hash(user.Id + ":" + handle);
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

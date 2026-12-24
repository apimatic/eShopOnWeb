using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public interface IBillingRecovery
{
    Task<bool> CheckNextAsync(CancellationToken ct);
}

internal sealed class SubscriptionService(CatalogContext db, MaxioGateway gateway, BillingSite site,
    ILogger<SubscriptionService> logger) : ISubscriptionService, IBillingRecovery
{
    private sealed record Receipt(int Id, SubscriptionDetails? Subscription = null);
    private string CustomerReference(string userId) => "customer-" + BillingClaim.Digest($"{site.Id}:{userId}");

    public Task<PlanCatalog> ListPlansAsync(CancellationToken ct) =>
        ExecuteAsync(gateway.ListOfferedAsync, ct);

    public Task<SubscriptionAccount> GetAccountAsync(string userId, CancellationToken ct) =>
        ExecuteAsync(async token =>
        {
            var reference = CustomerReference(userId);
            var customer = await gateway.LookupCustomerAsync(reference, token);
            var claims = await db.BillingClaims.AsNoTracking().Where(c => c.CustomerReference == reference &&
                (c.Family == null || c.Family == site.Family)).ToListAsync(token);
            var pending = claims.Any(c => c.ProviderId == null);
            var binding = claims.SingleOrDefault(c => c.Reference == reference);
            VerifyBinding(binding, customer);
            if (customer == null) return new SubscriptionAccount([], pending);
            var rows = await gateway.ListOwnedAsync(customer.Value, reference, token);
            return new SubscriptionAccount(rows.Select(MaxioGateway.Project).ToList(), pending);
        }, ct);

    public Task<Enrollment> SubscribeAsync(Shopper shopper, string productHandle, CancellationToken ct) =>
        ExecuteAsync(async token =>
        {
            var started = Stopwatch.GetTimestamp();
            var catalog = await gateway.ListOfferedAsync(token);
            if (catalog.IsTruncated) throw new BillingException(BillingFailure.IncompleteCatalog);
            var plan = catalog.Plans.SingleOrDefault(p => p.ProductHandle == productHandle)
                ?? throw new BillingException(BillingFailure.InvalidPlan);

            var reference = CustomerReference(shopper.UserId);
            var customer = new BillingClaim { Reference = reference, CustomerReference = reference, Site = site.Id };
            var (owner, _) = await EnsureAsync(customer, shopper, started, token);
            if (owner == null) return new Enrollment(null, false);

            var enrollment = new BillingClaim
            {
                Reference = "plan-" + BillingClaim.Digest($"{reference}:{site.Family.Length}:{site.Family}:{plan.ProductHandle}"),
                CustomerReference = reference, Site = site.Id, Family = site.Family,
                ProductHandle = plan.ProductHandle, CustomerId = owner.Id
            };
            var (receipt, created) = await EnsureAsync(enrollment, shopper, started, token);
            // Maxio can retain a failed signup as a subscription, even on a 422.
            // Keep the confirmed record visible on the account, but never confirm enrollment.
            if (receipt?.Subscription?.State == MaxioAdvancedBilling.Models.Enums.SubscriptionState.FailedToCreate.Value)
                throw new BillingException(BillingFailure.Rejected);
            return new Enrollment(receipt?.Subscription, created);
        }, ct);

    private async Task<(Receipt? Result, bool Created)> EnsureAsync(BillingClaim claim, Shopper shopper,
        long started, CancellationToken ct)
    {
        var existing = await db.BillingClaims.FindAsync([claim.Reference], ct);
        if (existing != null && existing.CustomerId != claim.CustomerId)
            throw new BillingException(BillingFailure.OwnershipConflict);
        // Do not race a still-dispatching writer to commit or release its row.
        if (existing is { ProviderId: null } && existing.CreatedUtc > DateTime.UtcNow.AddSeconds(-30))
            return (null, false);
        var found = await LookupAsync(claim, existing is { ProviderId: null }, ct);
        VerifyBinding(existing, found?.Id);
        if (existing != null)
        {
            if (existing.ProviderId == null && found != null) await CompleteAsync(existing, found, ct);
            return (found, false);
        }
        if (found == null && claim.ProductHandle == null &&
            (string.IsNullOrWhiteSpace(shopper.FirstName) || string.IsNullOrWhiteSpace(shopper.LastName)))
            throw new BillingException(BillingFailure.MissingNames);
        if (Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(24)) throw new BillingException(BillingFailure.Timeout);

        // One insert is both acquisition and durable dispatch intent. No network call holds an EF transaction.
        claim.ProviderId = found?.Id;
        if (!await TryClaimAsync(claim, ct))
        {
            var winner = await db.BillingClaims.AsNoTracking().SingleAsync(c => c.Reference == claim.Reference, ct);
            if (winner.ProviderId == null) return (null, false);
            var current = await LookupAsync(claim, false, ct);
            VerifyBinding(winner, current?.Id);
            return (current, false);
        }
        if (found != null) return (found, false);

        try
        {
            Receipt result;
            if (claim.ProductHandle == null)
            {
                result = new(await gateway.CreateCustomerAsync(shopper, claim.Reference, ct));
            }
            else
            {
                var subscription = await gateway.CreateSubscriptionAsync(claim, ct);
                result = new(subscription.SubscriptionId, subscription);
            }
            await CompleteAsync(claim, result, ct);
            return (result, true);
        }
        catch (Exception ex) when (ex is SdkException or BillingException or DbUpdateException or OperationCanceledException)
        {
            return (await ReconcileWriteAsync(claim, ex, ct), false);
        }
    }

    private async Task<bool> TryClaimAsync(BillingClaim claim, CancellationToken ct)
    {
        db.BillingClaims.Add(claim);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (db.Database.IsInMemory() ? ex is ArgumentException : IsSqlDuplicate(ex))
        {
            db.Entry(claim).State = EntityState.Detached;
            if (!await db.BillingClaims.AsNoTracking().AnyAsync(c => c.Reference == claim.Reference, ct)) throw;
            return false;
        }
    }

    private static bool IsSqlDuplicate(Exception ex) =>
        ex is DbUpdateException { InnerException: SqlException { Number: 2627 } };

    private static void VerifyBinding(BillingClaim? claim, int? id)
    {
        if (claim?.ProviderId != null && claim.ProviderId != id)
            throw new BillingException(BillingFailure.OwnershipConflict);
    }

    private async Task<Receipt?> LookupAsync(BillingClaim claim, bool reconcile, CancellationToken ct)
    {
        if (claim.ProductHandle == null)
        {
            var id = await gateway.LookupCustomerAsync(claim.Reference, ct);
            return id == null ? null : new Receipt(id.Value);
        }
        var sub = await gateway.FindEnrollmentAsync(claim, reconcile, ct);
        return sub == null ? null : new Receipt(sub.SubscriptionId, sub);
    }

    private async Task CompleteAsync(BillingClaim claim, Receipt receipt, CancellationToken ct)
    {
        claim.ProviderId = receipt.Id;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            await db.Entry(claim).ReloadAsync(ct);
            if (claim.ProviderId != receipt.Id) throw;
        }
    }

    private async Task<Receipt?> ReconcileWriteAsync(BillingClaim claim, Exception error, CancellationToken ct)
    {
        var status = (error as ApiException)?.StatusCode;
        logger.LogWarning("Billing write {Kind} returned {Status} ({Failure}); checking outcome",
            claim.ProductHandle == null ? "customer" : "subscription", (int?)status, error.GetType().Name);
        var rejected = error is AuthSchemeException || (int?)status is 400 or 401 or 403 or 404 or 409 or 429 or 422;
        if (!ct.IsCancellationRequested && status is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden))
        {
            try
            {
                var found = await LookupAsync(claim, true, ct);
                if (found != null)
                {
                    await CompleteAsync(claim, found, ct);
                    return found;
                }
            }
            catch (Exception ex) when (ex is SdkException or BillingException or DbUpdateException or OperationCanceledException)
            {
                logger.LogWarning("Could not confirm billing write; scheduling recovery ({Failure})", ex.GetType().Name);
                return null;
            }
        }
        if (!rejected || ct.IsCancellationRequested) return null;

        // Only a definite refusal releases the claim. Neither a timeout nor an empty recovery lookup does.
        db.Remove(claim);
        await db.SaveChangesAsync(ct);
        if (error is ApiException<CreateCustomerError> customer && customer.Error.TryGetCustomerErrorResponseModel(out _) ||
            error is ApiException<CreateSubscriptionError> subscription && subscription.Error.TryGetErrorListResponseModel(out _))
            throw new BillingException(BillingFailure.Rejected);
        throw Translate(error);
    }

    public async Task<bool> CheckNextAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var claim = await db.BillingClaims.Where(c => c.Site == site.Id && c.ProviderId == null &&
            (c.Family == null || c.Family == site.Family) && c.CheckAfterUtc <= now)
            .OrderBy(c => c.CheckAfterUtc).FirstOrDefaultAsync(ct);
        if (claim == null) return false;
        var age = now - claim.CreatedUtc;
        claim.CheckAfterUtc = now.AddMinutes(Math.Clamp(age.TotalMinutes, 1, 60));
        await db.SaveChangesAsync(ct);
        var result = await LookupAsync(claim, true, ct);
        if (result != null) await CompleteAsync(claim, result, ct);
        else if (age > TimeSpan.FromMinutes(10)) logger.LogError("Billing write still unconfirmed after {Age}", age);
        return true;
    }

    private async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            return await operation(budget.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.Timeout);
        }
        catch (SdkException ex)
        {
            logger.LogWarning("Billing request error {Type}, status {Status}", ex.GetType().Name, (int?)(ex as ApiException)?.StatusCode);
            throw Translate(ex);
        }
    }

    private static BillingException Translate(Exception ex) => new(ex switch
    {
        SdkTimeoutException => BillingFailure.Timeout,
        SdkConnectionException => BillingFailure.Unavailable,
        ApiException api when (int)api.StatusCode is 400 or 422 => BillingFailure.Rejected,
        ApiException api when (int)api.StatusCode == 409 => BillingFailure.OwnershipConflict,
        ApiException api when (int)api.StatusCode == 429 || (int)api.StatusCode >= 500 => BillingFailure.Unavailable,
        _ => BillingFailure.InvalidResponse
    });
}

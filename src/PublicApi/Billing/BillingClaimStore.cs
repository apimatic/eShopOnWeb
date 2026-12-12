using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Claims written to the application's own store (<see cref="CatalogContext"/>) BEFORE a write to Maxio.
/// The insert is the duplicate guard: the primary key makes the store refuse a second claim for the same
/// user (customer) or the same user + plan (subscription) — enforced by SQL Server and by the EF in-memory
/// provider alike.
/// </summary>
public sealed class BillingClaimStore
{
    private readonly CatalogContext _db;
    private readonly ILogger<BillingClaimStore> _logger;

    public BillingClaimStore(CatalogContext db, ILogger<BillingClaimStore> logger)
    {
        _db = db;
        _logger = logger;
    }

    /// <summary>Inserts the claim. Returns false when the store refuses it because the key already exists.</summary>
    public async Task<bool> TryClaimAsync<TClaim>(TClaim claim, CancellationToken cancellationToken) where TClaim : class
    {
        var entry = _db.Add(claim);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            // Second claim for the same key: refused by the store. Forget the rejected instance so the
            // existing row can be loaded into this context.
            entry.State = EntityState.Detached;
            _logger.LogInformation("Billing claim for {ClaimType} refused: one already exists.", typeof(TClaim).Name);
            return false;
        }
    }

    /// <summary>
    /// SQL Server reports a primary-key violation as <see cref="DbUpdateException"/>; the EF in-memory provider
    /// reports it as <see cref="ArgumentException"/> ("An item with the same key has already been added") —
    /// verified by the concurrent double-submit integration test.
    /// </summary>
    private static bool IsDuplicateKey(Exception ex) => ex switch
    {
        DbUpdateConcurrencyException => false,
        DbUpdateException => true,
        ArgumentException ae => ae.Message.Contains("same key", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    public Task<BillingCustomer?> FindCustomerAsync(string customerReference, CancellationToken cancellationToken) =>
        _db.BillingCustomers.SingleOrDefaultAsync(c => c.CustomerReference == customerReference, cancellationToken);

    public Task<SubscriptionClaim?> FindSubscriptionClaimAsync(string customerReference, string planHandle, CancellationToken cancellationToken) =>
        _db.SubscriptionClaims.SingleOrDefaultAsync(c => c.CustomerReference == customerReference && c.PlanHandle == planHandle, cancellationToken);

    public async Task<IReadOnlyList<SubscriptionClaim>> ListUnsettledSubscriptionClaimsAsync(string customerReference, CancellationToken cancellationToken) =>
        await _db.SubscriptionClaims
            .Where(c => c.CustomerReference == customerReference && c.State != BillingClaimState.Recorded)
            .ToListAsync(cancellationToken);

    /// <summary>Re-reads a tracked claim from the store (another request may have recorded it meanwhile).</summary>
    public Task ReloadAsync<TClaim>(TClaim claim, CancellationToken cancellationToken) where TClaim : class =>
        _db.Entry(claim).ReloadAsync(cancellationToken);

    /// <summary>Persists state changes on tracked claims. Uses no request token: a recorded outcome must not be lost to a disconnect.</summary>
    public Task SaveAsync() => _db.SaveChangesAsync(CancellationToken.None);

    /// <summary>Removes a claim once Maxio has refused the write (nothing was created), so the user can try again.</summary>
    public async Task ReleaseAsync<TClaim>(TClaim claim) where TClaim : class
    {
        _db.Remove(claim);
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Already gone.
        }
    }
}

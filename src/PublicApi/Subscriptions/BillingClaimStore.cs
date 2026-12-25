using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>The primary key is the arbiter; an existence check alone is not a claim.</summary>
public sealed class BillingClaimStore
{
    public const string CustomerKind = "customer";
    public const string SubscriptionKind = "subscription";
    public const string Pending = "Pending";
    public const string Unknown = "Unknown";
    public const string Complete = "Complete";

    private readonly CatalogContext _db;
    public BillingClaimStore(CatalogContext db) => _db = db;

    public async Task<(BillingClaim Claim, bool Acquired)> TryClaimAsync(
        string userId, string kind, string handle, CancellationToken ct)
    {
        var claim = new BillingClaim
        {
            UserId = userId, Kind = kind, ProductHandle = handle,
            Reference = Guid.NewGuid().ToString("N"), State = Pending,
            CreatedAt = DateTimeOffset.UtcNow
        };
        try
        {
            _db.BillingClaims.Add(claim);
            await _db.SaveChangesAsync(ct);
            return (claim, true);
        }
        catch (Exception ex) when (IsPossibleDuplicate(ex))
        {
            _db.Entry(claim).State = EntityState.Detached;
            var existing = await _db.BillingClaims.AsNoTracking().SingleOrDefaultAsync(
                x => x.UserId == userId && x.Kind == kind && x.ProductHandle == handle, ct);
            // Never disguise unrelated database failures as a duplicate.
            if (existing is null) throw;
            return (existing, false);
        }
    }

    private bool IsPossibleDuplicate(Exception ex)
    {
        if (ex is DbUpdateException { InnerException: SqlException sql } &&
            (sql.Number == 2601 || sql.Number == 2627)) return true;
        // EF's in-memory provider rejects duplicate primary keys with ArgumentException.
        return _db.Database.IsInMemory() && ex is ArgumentException;
    }

    public Task<BillingClaim?> GetAsync(string userId, string kind, string handle, CancellationToken ct) =>
        _db.BillingClaims.AsNoTracking().SingleOrDefaultAsync(
            x => x.UserId == userId && x.Kind == kind && x.ProductHandle == handle, ct);

    public Task<bool> HasPendingSubscriptionsAsync(string userId, CancellationToken ct) =>
        _db.BillingClaims.AsNoTracking().AnyAsync(
            x => x.UserId == userId && x.Kind == SubscriptionKind && x.State != Complete, ct);

    public async Task CompleteAsync(BillingClaim claim, int providerId, CancellationToken ct)
    {
        claim.State = Complete;
        claim.ProviderId = providerId;
        claim.Version++;
        await _db.SaveChangesAsync(ct);
    }

    public async Task MarkUnknownAsync(BillingClaim claim, CancellationToken ct)
    {
        claim.State = Unknown;
        claim.Version++;
        await _db.SaveChangesAsync(ct);
    }

    public async Task RemoveAsync(BillingClaim claim, CancellationToken ct)
    {
        _db.BillingClaims.Remove(claim);
        await _db.SaveChangesAsync(ct);
    }
}

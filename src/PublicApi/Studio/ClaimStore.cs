using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public enum ClaimOutcome
{
    /// <summary>This caller owns the claim and may make the studio call.</summary>
    Won,
    /// <summary>Someone else holds a completed claim.</summary>
    Done,
    /// <summary>Someone else holds a claim that is still in flight.</summary>
    InFlight,
    /// <summary>The claim that is in flight is older than the lease; the holder is presumed dead.</summary>
    Stale,
}

/// <summary>
/// Durable claims on studio writes, kept in the identity database. The primary key refuses a second claim for the same
/// operation, so two requests (a double tap, an app resend, two instances) can never both reach the studio.
/// </summary>
public class ClaimStore
{
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _time;

    public ClaimStore(IServiceScopeFactory scopes, TimeProvider time)
    {
        _scopes = scopes;
        _time = time;
    }

    /// <summary>Claim first, then call the studio. The store's primary key is what refuses the second claimant.</summary>
    public async Task<(ClaimOutcome Outcome, StudioClaim? Existing)> TryClaimAsync(string key, string userId, string kind, CancellationToken ct)
    {
        using (var scope = _scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
            db.StudioClaims.Add(new StudioClaim
            {
                Key = key,
                UserId = userId,
                Kind = kind,
                Status = StudioClaimStatus.InFlight,
                CreatedUtc = _time.GetUtcNow().UtcDateTime,
            });
            try
            {
                await db.SaveChangesAsync(ct);
                return (ClaimOutcome.Won, null);
            }
            catch (Exception ex) when (ex is DbUpdateException or ArgumentException or InvalidOperationException)
            {
                // the claim exists already (primary key); read who holds it below
            }
        }

        var existing = await GetAsync(key, ct);
        if (existing is null)
        {
            // released between our refused insert and the read: the caller simply asks again
            return (ClaimOutcome.InFlight, null);
        }
        if (existing.Status == StudioClaimStatus.Done) return (ClaimOutcome.Done, existing);
        var age = _time.GetUtcNow().UtcDateTime - existing.CreatedUtc;
        return (age > Lease ? ClaimOutcome.Stale : ClaimOutcome.InFlight, existing);
    }

    public async Task<StudioClaim?> GetAsync(string key, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        return await db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
    }

    public async Task CompleteAsync(string key, string providerRef, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var row = await db.StudioClaims.FirstOrDefaultAsync(c => c.Key == key, ct);
        if (row is null) return;
        row.Status = StudioClaimStatus.Done;
        row.ProviderRef = providerRef;
        await db.SaveChangesAsync(ct);
    }

    public async Task ReleaseAsync(string key)
    {
        // runs on error paths: not tied to the request's cancellation, or a timed out request would keep its claim
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var row = await db.StudioClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (row is null) return;
        db.StudioClaims.Remove(row);
        await db.SaveChangesAsync();
    }

    /// <summary>Removes the booking claims that point at a studio reference (after the booking was cancelled).</summary>
    public async Task ReleaseByReferenceAsync(string userId, string kind, string providerRef)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var rows = await db.StudioClaims.Where(c => c.UserId == userId && c.Kind == kind && c.ProviderRef == providerRef).ToListAsync();
        if (rows.Count == 0) return;
        db.StudioClaims.RemoveRange(rows);
        await db.SaveChangesAsync();
    }
}

using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public enum ClaimOutcome
{
    /// <summary>A fresh claim: this caller makes the Mindbody call.</summary>
    Won,
    /// <summary>The previous holder's lease ran out while Pending: this caller must re-read Mindbody before writing.</summary>
    TookOver,
    /// <summary>Somebody else holds the claim.</summary>
    Lost,
}

/// <summary>
/// The claim store: one <see cref="StudioClaim"/> row per write, in the identity database. The primary key refuses a
/// second claim, so a double-click, a client retry or a second instance never reaches Mindbody twice.
/// </summary>
public class StudioClaims
{
    public static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    private readonly IServiceScopeFactory _scopes;

    public StudioClaims(IServiceScopeFactory scopes) => _scopes = scopes;

    private (IServiceScope Scope, AppIdentityDbContext Db) Open()
    {
        var scope = _scopes.CreateScope();
        return (scope, scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>());
    }

    public async Task<ClaimOutcome> TryClaimAsync(string key, string owner, CancellationToken ct)
    {
        var (scope, db) = Open();
        using (scope)
        {
            db.StudioClaims.Add(new StudioClaim
            {
                Key = key,
                OwnerUserId = owner,
                Status = "Pending",
                LeaseUntilUtc = DateTime.UtcNow + Lease,
            });
            try
            {
                await db.SaveChangesAsync(ct);
                return ClaimOutcome.Won;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                db.ChangeTracker.Clear();
            }

            // Lost the insert. Take the claim over only if it is Pending and its lease has run out.
            var row = await db.StudioClaims.FirstOrDefaultAsync(c => c.Key == key, ct);
            if (row == null) return ClaimOutcome.Lost; // released between the two reads: the caller loops
            if (row.Status == "Pending" && row.LeaseUntilUtc < DateTime.UtcNow)
            {
                row.LeaseUntilUtc = DateTime.UtcNow + Lease;
                row.OwnerUserId = owner;
                row.Version = Guid.NewGuid();
                try
                {
                    await db.SaveChangesAsync(ct);
                    return ClaimOutcome.TookOver;
                }
                catch (DbUpdateConcurrencyException) { }
            }
            return ClaimOutcome.Lost;
        }
    }

    /// <summary>
    /// Waits for the claim's holder to finish. Returns the settled row, or null when the claim was released or its
    /// lease expired (the caller then claims again). A holder still working when the budget ends is "in progress".
    /// </summary>
    public async Task<StudioClaim?> AwaitSettledAsync(string key, CancellationToken ct)
    {
        while (true)
        {
            var (scope, db) = Open();
            using (scope)
            {
                var row = await db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
                if (row == null) return null;
                if (row.Status == "Settled") return row;
                if (row.LeaseUntilUtc < DateTime.UtcNow) return null;
            }
            try { await Task.Delay(PollInterval, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw new StudioException(409, "The same request is still in progress; repeat it shortly.", "in_progress");
            }
        }
    }

    public async Task<StudioClaim?> GetAsync(string key, CancellationToken ct)
    {
        var (scope, db) = Open();
        using (scope)
            return await db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
    }

    public async Task SettleAsync(string key, string? resultId, object result, CancellationToken ct)
    {
        var (scope, db) = Open();
        using (scope)
        {
            var row = await db.StudioClaims.FirstAsync(c => c.Key == key, ct);
            row.Status = "Settled";
            row.ResultId = resultId;
            row.ResultJson = JsonSerializer.Serialize(result);
            row.Version = Guid.NewGuid();
            await db.SaveChangesAsync(ct);
        }
    }

    public async Task ReleaseAsync(string key)
    {
        var (scope, db) = Open();
        using (scope)
        {
            var row = await db.StudioClaims.FirstOrDefaultAsync(c => c.Key == key);
            if (row == null) return;
            db.StudioClaims.Remove(row);
            try { await db.SaveChangesAsync(); }
            catch (DbUpdateConcurrencyException) { }
        }
    }

    /// <summary>A settled booking claim of this user whose recorded Mindbody id is <paramref name="resultId"/>.</summary>
    public async Task<StudioClaim?> FindBookingAsync(string owner, string kind, string resultId, CancellationToken ct)
    {
        var (scope, db) = Open();
        using (scope)
        {
            var prefix = kind + ":" + owner + ":";
            return await db.StudioClaims.AsNoTracking()
                .Where(c => c.Status == "Settled" && c.ResultId == resultId && c.Key.StartsWith(prefix))
                .FirstOrDefaultAsync(ct);
        }
    }
}

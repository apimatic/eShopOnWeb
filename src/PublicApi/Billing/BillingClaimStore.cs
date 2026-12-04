using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public enum ClaimOutcome { Taken, Refused }

public record ClaimState(string Status, long? ResultId, DateTimeOffset CreatedAt);

/// <summary>
/// Claims for billing writes, kept in the catalog database. The primary key on <c>Key</c>
/// refuses the second claim; every operation uses its own context so a refused insert
/// never poisons a change tracker.
/// </summary>
public class BillingClaimStore
{
    private readonly IServiceScopeFactory _scopes;

    public BillingClaimStore(IServiceScopeFactory scopes) => _scopes = scopes;

    public async Task<ClaimOutcome> TryClaimAsync(string key, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        db.BillingClaims.Add(new BillingClaim { Key = key });
        try
        {
            await db.SaveChangesAsync(ct);
            return ClaimOutcome.Taken;
        }
        // SQL Server reports a duplicate key as DbUpdateException; the in-memory provider throws
        // ArgumentException/InvalidOperationException for the same duplicate.
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException or InvalidOperationException)
        {
            // Only a refusal if the row is really there; any other failure is a real error.
            if (await GetAsync(key, ct) != null) return ClaimOutcome.Refused;
            throw;
        }
    }

    public async Task<ClaimState?> GetAsync(string key, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var c = await db.BillingClaims.AsNoTracking().FirstOrDefaultAsync(x => x.Key == key, ct);
        return c == null ? null : new ClaimState(c.Status, c.ResultId, c.CreatedAt);
    }

    public async Task CompleteAsync(string key, long resultId, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var c = await db.BillingClaims.FirstOrDefaultAsync(x => x.Key == key, ct);
        if (c == null) return;
        c.Status = BillingClaim.Done;
        c.ResultId = resultId;
        await db.SaveChangesAsync(CancellationToken.None);
    }

    public async Task ReleaseAsync(string key)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var c = await db.BillingClaims.FirstOrDefaultAsync(x => x.Key == key);
        if (c == null) return;
        db.BillingClaims.Remove(c);
        try { await db.SaveChangesAsync(); } catch (DbUpdateException) { /* already released by someone else */ }
    }
}

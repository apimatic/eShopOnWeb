using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// claim -> SDK call -> record result. The primary key (Operation, Key) refuses the second claimant, who then
/// waits for the first to settle and gets the same result.
/// </summary>
public class ClaimStore
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(2);
    private readonly IServiceScopeFactory _scopes;

    public ClaimStore(IServiceScopeFactory scopes) => _scopes = scopes;

    public async Task<string> RunOnceAsync(string operation, string key, Func<CancellationToken, Task<string>> work, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (await TryInsertAsync(operation, key, ct))
            {
                string result;
                try
                {
                    result = await work(ct);
                }
                catch
                {
                    // The provider refused (or the outcome could not be settled): release so a caller can try again.
                    await DeleteAsync(operation, key, CancellationToken.None);
                    throw;
                }
                await SettleAsync(operation, key, result, CancellationToken.None);
                return result;
            }

            var existing = await ReadAsync(operation, key, ct);
            if (existing is null) continue; // released meanwhile: take the claim ourselves
            if (existing.Status == ClaimStatus.Settled && existing.ResultRef is not null) return existing.ResultRef;
            if (DateTime.UtcNow - existing.UpdatedUtc > StaleAfter)
            {
                await DeleteAsync(operation, key, ct);
                continue;
            }
            await Task.Delay(200, ct); // budget expiry surfaces as cancellation, mapped to 409 "in progress" by BillingService
        }
    }

    private async Task<bool> TryInsertAsync(string operation, string key, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        db.OperationClaims.Add(new OperationClaim { Operation = operation, Key = key, Status = ClaimStatus.Pending, UpdatedUtc = DateTime.UtcNow });
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            return false; // the store refused: a claim for this (operation, key) exists
        }
    }

    private async Task<OperationClaim?> ReadAsync(string operation, string key, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await db.OperationClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Operation == operation && c.Key == key, ct);
    }

    private async Task SettleAsync(string operation, string key, string result, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var row = await db.OperationClaims.FirstOrDefaultAsync(c => c.Operation == operation && c.Key == key, ct);
        if (row is null) return;
        row.Status = ClaimStatus.Settled;
        row.ResultRef = result;
        row.UpdatedUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    private async Task DeleteAsync(string operation, string key, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var row = await db.OperationClaims.FirstOrDefaultAsync(c => c.Operation == operation && c.Key == key, ct);
        if (row is null) return;
        db.OperationClaims.Remove(row);
        try { await db.SaveChangesAsync(ct); } catch (DbUpdateException) { }
    }
}

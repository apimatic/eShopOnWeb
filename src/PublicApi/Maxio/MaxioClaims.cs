using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Insert-or-fail claims kept in the catalog database (the store this app already owns).
/// Every operation uses its own scope so one claim never interferes with the request's tracked entities.
/// </summary>
public sealed class MaxioClaims
{
    private readonly IServiceScopeFactory _scopes;

    public MaxioClaims(IServiceScopeFactory scopes)
    {
        _scopes = scopes;
    }

    /// <summary>Inserts the claim; false when a claim with that key already exists.</summary>
    public async Task<bool> TryClaimAsync(string key, string reference, string fingerprint, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        try
        {
            db.MaxioClaims.Add(new MaxioClaim
            {
                Key = key,
                Reference = reference,
                Fingerprint = fingerprint,
                State = MaxioClaim.Pending,
            });
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception)
        {
            // Refused: a claim with that key exists (anything else is a real failure).
            if (await ExistsAsync(key, ct)) return false;
            throw;
        }
    }

    private async Task<bool> ExistsAsync(string key, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await db.MaxioClaims.AsNoTracking().AnyAsync(c => c.Key == key, ct);
    }

    public async Task<MaxioClaim?> GetAsync(string key, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
    }

    public Task CompleteAsync(string key, string resultJson, CancellationToken ct) =>
        UpdateAsync(key, c => { c.State = MaxioClaim.Done; c.Result = resultJson; }, ct);

    public Task MarkUnknownAsync(string key, CancellationToken ct) =>
        UpdateAsync(key, c => c.State = MaxioClaim.Unknown, ct);

    public Task ResetPendingAsync(string key, CancellationToken ct) =>
        UpdateAsync(key, c => c.State = MaxioClaim.Pending, ct);

    private async Task UpdateAsync(string key, Action<MaxioClaim> change, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var row = await db.MaxioClaims.FirstOrDefaultAsync(c => c.Key == key, ct);
        if (row is null) return;
        change(row);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Frees the key (the provider refused the write, so the next request may try again).</summary>
    public async Task ReleaseAsync(string key)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var row = await db.MaxioClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (row is null) return;
        db.MaxioClaims.Remove(row);
        await db.SaveChangesAsync();
    }
}

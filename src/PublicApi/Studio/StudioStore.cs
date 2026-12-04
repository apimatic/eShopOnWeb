using System;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Short-lived database work for the claim rows. Each call uses its own context, so a refused insert never poisons
/// a later read. A change is guarded by the row's lease (a concurrency token): of two callers racing to take over
/// the same row, one save succeeds and the other is refused.
/// </summary>
public sealed class StudioStore
{
    private readonly IServiceScopeFactory _scopes;

    public StudioStore(IServiceScopeFactory scopes) => _scopes = scopes;

    public async Task<T> Db<T>(Func<CatalogContext, Task<T>> work)
    {
        using var scope = _scopes.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<CatalogContext>());
    }

    /// <summary>Inserts a claim row. False when the primary key refuses it because the claim already exists.</summary>
    public async Task<bool> TryInsertAsync<T>(T row) where T : class
    {
        try
        {
            await Db(async c => { c.Add(row); return await c.SaveChangesAsync(); });
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            // SQL Server refuses a duplicate primary key with DbUpdateException; the in-memory store throws ArgumentException for it
            return false;
        }
    }

    /// <summary>Changes a row if it exists and passes the guard. False when it is gone, fails the guard, or another save got there first.</summary>
    public async Task<bool> MutateAsync<T>(Func<CatalogContext, Task<T?>> find, Func<T, bool> guard, Action<T> change) where T : class
    {
        try
        {
            return await Db(async c =>
            {
                var row = await find(c);
                if (row is null || !guard(row)) return false;
                change(row);
                await c.SaveChangesAsync();
                return true;
            });
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
    }

    public async Task DeleteAsync<T>(Func<CatalogContext, Task<T?>> find, Func<T, bool> guard) where T : class
    {
        try
        {
            await Db(async c =>
            {
                var row = await find(c);
                if (row is null || !guard(row)) return 0;
                c.Remove(row);
                return await c.SaveChangesAsync();
            });
        }
        catch (DbUpdateConcurrencyException)
        {
            // someone else changed or removed it first: nothing left for us to free
        }
    }
}

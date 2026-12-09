using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// claim -> Maxio call -> record the result on the claim. Two identical requests make one
/// provider write and both get the same success.
/// </summary>
public class ClaimStore
{
    private readonly IServiceProvider _services;
    private static readonly TimeSpan PollEvery = TimeSpan.FromMilliseconds(250);

    public ClaimStore(IServiceProvider services)
    {
        _services = services;
    }

    private CatalogContext NewContext() =>
        new(_services.GetRequiredService<DbContextOptions<CatalogContext>>());

    /// <param name="keepResultFor">How long a finished result is handed to a repeat of the same request.
    /// Zero for state transitions: those converge on the subscription's own state instead.</param>
    public async Task<T> RunOnce<T>(string key, Func<Task<T>> work, TimeSpan keepResultFor, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (await TryClaim(key))
            {
                try
                {
                    var result = await work();
                    await Finish(key, result, keepResultFor);
                    return result;
                }
                catch
                {
                    await Release(key); // provider refused or failed: release so a waiter proceeds itself
                    throw;
                }
            }

            // Claim refused: wait for the first request's result.
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                using var ctx = NewContext();
                var row = await ctx.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
                if (row is null) break; // released: claim it ourselves
                if (row.Done)
                {
                    if (DateTime.UtcNow - row.UpdatedAtUtc > keepResultFor.Add(TimeSpan.FromSeconds(15)))
                    {
                        await Release(key);
                        break;
                    }
                    if (row.ResultJson is not null)
                        return JsonSerializer.Deserialize<T>(row.ResultJson)!;
                    break;
                }
                await Task.Delay(PollEvery, ct);
            }
        }
    }

    private async Task<bool> TryClaim(string key)
    {
        using var ctx = NewContext();
        try
        {
            ctx.MaxioClaims.Add(new MaxioClaim { Key = key, Done = false, UpdatedAtUtc = DateTime.UtcNow });
            await ctx.SaveChangesAsync();
            return true;
        }
        catch (Exception) when (RowExists(key))
        {
            return false;
        }
    }

    private bool RowExists(string key)
    {
        using var ctx = NewContext();
        return ctx.MaxioClaims.Any(c => c.Key == key);
    }

    private async Task Finish<T>(string key, T result, TimeSpan keepResultFor)
    {
        using var ctx = NewContext();
        var row = await ctx.MaxioClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (row is null) return;
        if (keepResultFor <= TimeSpan.Zero)
        {
            ctx.MaxioClaims.Remove(row);
        }
        else
        {
            row.Done = true;
            row.ResultJson = JsonSerializer.Serialize(result);
            row.UpdatedAtUtc = DateTime.UtcNow;
        }
        await ctx.SaveChangesAsync();
    }

    private async Task Release(string key)
    {
        using var ctx = NewContext();
        var row = await ctx.MaxioClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (row is null) return;
        ctx.MaxioClaims.Remove(row);
        try { await ctx.SaveChangesAsync(); } catch (DbUpdateConcurrencyException) { }
    }
}

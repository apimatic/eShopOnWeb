using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Claim -> SDK call -> record the result on the claim. The store (primary key on the claim key) refuses a second claim,
/// and the second caller waits for the first claim to settle and answers with its result.
/// </summary>
public class MaxioClaimService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(150);
    private readonly IServiceScopeFactory _scopes;

    public MaxioClaimService(IServiceScopeFactory scopes)
    {
        _scopes = scopes;
    }

    /// <summary>
    /// Runs <paramref name="action"/> once per claim key. The action returns the result reference to record on the claim,
    /// or null to leave the claim in the Unknown state (the outcome could not be settled).
    /// A <see cref="BillingException"/> or any other exception from the action releases the claim.
    /// </summary>
    public async Task<ClaimOutcome> RunAsync(string key, Func<CancellationToken, Task<string?>> action, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + MaxioSettings.RequestBudget;
        while (true)
        {
            if (await TryClaimAsync(key, ct))
            {
                string? result;
                try
                {
                    result = await action(ct);
                }
                catch
                {
                    await ReleaseAsync(key);
                    throw;
                }

                await SetStateAsync(key, result is null ? MaxioClaim.Unknown : MaxioClaim.Settled, result);
                return new ClaimOutcome(result, false);
            }

            // Second caller: wait for the first claim to settle.
            while (true)
            {
                var existing = await ReadAsync(key, ct);
                if (existing is null) break;                       // released after a refusal: take the claim ourselves
                if (existing.State == MaxioClaim.Settled) return new ClaimOutcome(existing.ResultRef, true);
                if (existing.State == MaxioClaim.Unknown)
                    throw new BillingException(409, "An earlier identical request is still being confirmed with the billing system; try again shortly.");
                if (DateTime.UtcNow >= deadline)
                    throw new BillingException(409, "An identical request is still in progress.");
                await Task.Delay(PollInterval, ct);
            }
        }
    }

    /// <summary>Reads a settled claim's result reference, or null when the claim is absent or not settled.</summary>
    public async Task<string?> ReadSettledAsync(string key, CancellationToken ct)
    {
        var existing = await ReadAsync(key, ct);
        return existing is { State: MaxioClaim.Settled } ? existing.ResultRef : null;
    }

    /// <summary>Settles an Unknown claim once the caller has confirmed what Maxio holds.</summary>
    public Task SettleUnknownAsync(string key, string? result) =>
        SetStateAsync(key, result is null ? MaxioClaim.Unknown : MaxioClaim.Settled, result);

    private async Task<bool> TryClaimAsync(string key, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        try
        {
            db.MaxioClaims.Add(new MaxioClaim { ClaimKey = key });
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception)
        {
            if (await ExistsAsync(key, ct)) return false;        // the store refused the second claim
            throw;
        }
    }

    private async Task<bool> ExistsAsync(string key, CancellationToken ct) => await ReadAsync(key, ct) is not null;

    private async Task<MaxioClaim?> ReadAsync(string key, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ClaimKey == key, ct);
    }

    private async Task SetStateAsync(string key, string state, string? result)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var claim = await db.MaxioClaims.FirstOrDefaultAsync(c => c.ClaimKey == key);
        if (claim is null) return;
        claim.State = state;
        claim.ResultRef = result;
        await db.SaveChangesAsync();
    }

    private async Task ReleaseAsync(string key)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var claim = await db.MaxioClaims.FirstOrDefaultAsync(c => c.ClaimKey == key);
        if (claim is null) return;
        db.MaxioClaims.Remove(claim);
        await db.SaveChangesAsync();
    }
}

/// <summary>Result of a claimed write: the recorded result reference, and whether this caller reused another caller's result.</summary>
public record ClaimOutcome(string? Result, bool Reused);

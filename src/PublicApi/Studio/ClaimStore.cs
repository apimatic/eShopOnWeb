using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Claim → Mindbody call → record result. The claim is an insert whose primary key refuses the second caller;
/// the second caller waits for the first to settle and answers with the first one's recorded result.
/// </summary>
public class ClaimStore
{
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(250);

    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<ClaimStore> _log;

    public ClaimStore(IServiceScopeFactory scopes, ILogger<ClaimStore> log)
    {
        _scopes = scopes; _log = log;
    }

    /// <summary>The work receives <c>true</c> when an earlier attempt's outcome is unknown and must be re-read first.</summary>
    public async Task<string> RunAsync(string key, string kind, string owner, Func<bool, CancellationToken, Task<(string ResultJson, string? ProviderId)>> work, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            bool takeover;
            if (await TryInsertAsync(key, kind, owner, ct)) takeover = false;
            else
            {
                var row = await ReadAsync(key, ct);
                if (row is null) continue;                       // released between the refusal and the read
                if (row.State == StudioClaim.Done && row.ResultJson is not null) return row.ResultJson;
                if (row.State == StudioClaim.Pending && DateTime.UtcNow - row.UpdatedUtc < Lease)
                {
                    await WaitAsync(ct);
                    continue;
                }
                // Released (refused earlier), Unknown (outcome unsettled) or an expired lease: exactly one caller takes it.
                if (!await TryTakeAsync(key, row.Version, owner, ct)) { await WaitAsync(ct); continue; }
                takeover = row.State != StudioClaim.Released;
            }

            try
            {
                var (json, providerId) = await work(takeover, ct);
                await SetAsync(key, StudioClaim.Done, json, providerId);
                return json;
            }
            catch (UnknownOutcomeException)
            {
                await SetAsync(key, StudioClaim.Unknown, null, null);
                throw;
            }
            catch (StudioException)
            {
                await SetAsync(key, StudioClaim.Released, null, null);   // the provider refused: a corrected retry may proceed
                throw;
            }
            catch (OperationCanceledException)
            {
                await SetAsync(key, StudioClaim.Unknown, null, null);
                throw;
            }
            catch
            {
                await SetAsync(key, StudioClaim.Unknown, null, null);
                throw;
            }
        }
    }

    public async Task<StudioClaim?> ReadAsync(string key, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
    }

    public async Task<StudioClaim?> FindByProviderAsync(string kind, string providerId, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await db.StudioClaims.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Kind == kind && c.ProviderId == providerId && c.State == StudioClaim.Done, ct);
    }

    /// <summary>Marks a finished claim so the same key can be used again (e.g. rebooking after a cancel).</summary>
    public Task ReleaseAsync(string key) => SetAsync(key, StudioClaim.Released, null, null, keepResult: false);

    private async Task WaitAsync(CancellationToken ct)
    {
        try { await Task.Delay(Poll, ct); }
        catch (OperationCanceledException) { throw new StudioException(409, "The same request is still in progress; retry shortly."); }
    }

    private async Task<bool> TryInsertAsync(string key, string kind, string owner, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        db.StudioClaims.Add(new StudioClaim { Key = key, Kind = kind, Owner = owner, State = StudioClaim.Pending, CreatedUtc = DateTime.UtcNow, UpdatedUtc = DateTime.UtcNow });
        try { await db.SaveChangesAsync(ct); return true; }
        catch (DbUpdateException) { return false; }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { return false; }   // in-memory provider: duplicate key on Add
    }

    private async Task<bool> TryTakeAsync(string key, int version, string owner, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var row = await db.StudioClaims.FirstOrDefaultAsync(c => c.Key == key, ct);
        if (row is null || row.Version != version) return false;
        row.State = StudioClaim.Pending; row.Owner = owner; row.UpdatedUtc = DateTime.UtcNow; row.Version++;
        try { await db.SaveChangesAsync(ct); return true; }
        catch (DbUpdateConcurrencyException) { return false; }
    }

    private async Task SetAsync(string key, string state, string? json, string? providerId, bool keepResult = true)
    {
        // runs after the provider call: never tied to the request's cancellation
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var row = await db.StudioClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (row is null) return;
        row.State = state; row.UpdatedUtc = DateTime.UtcNow; row.Version++;
        if (state == StudioClaim.Done) { row.ResultJson = json; row.ProviderId = providerId; }
        else if (!keepResult) { row.ResultJson = null; }
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateConcurrencyException) { _log.LogWarning("Claim {Key} was taken over while settling.", key); }
    }
}

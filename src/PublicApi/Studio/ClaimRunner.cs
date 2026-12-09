using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A write finished in a way that left its result unreadable (the provider may have acted).</summary>
public sealed class UnknownOutcomeException : Exception
{
    public UnknownOutcomeException(string message) : base(message) { }
}

/// <summary>
/// Makes one intent happen once. Order for every write: claim (insert-or-fail on a primary key) →
/// provider call → record the result. A second request for the same intent waits for the recorded
/// result and returns it as its own success; if the first request's claim is released because the
/// provider refused, the waiting request proceeds itself.
/// </summary>
public sealed class ClaimRunner
{
    /// <summary>A claim older than this with no recorded result was abandoned (the call budget is shorter).</summary>
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PollEvery = TimeSpan.FromMilliseconds(200);

    private readonly IServiceScopeFactory _scopes;
    private readonly MindbodyGateway _gateway;
    private readonly TimeProvider _time;
    private readonly ILogger<ClaimRunner> _logger;

    public ClaimRunner(IServiceScopeFactory scopes, MindbodyGateway gateway, TimeProvider time, ILogger<ClaimRunner> logger)
    {
        _scopes = scopes;
        _gateway = gateway;
        _time = time;
        _logger = logger;
    }

    /// <param name="lookup">The recorded result for this intent, or null.</param>
    /// <param name="reconcile">Re-reads the provider for what the write would have created, or null.</param>
    /// <param name="write">The provider write; SDK exceptions escape raw.</param>
    /// <param name="persist">Records the result (idempotent).</param>
    public async Task<T> RunAsync<T>(string key,
        Func<Task<T?>> lookup,
        Func<CancellationToken, Task<T?>> reconcile,
        Func<CancellationToken, Task<T>> write,
        Func<T, Task> persist,
        CancellationToken ct) where T : class
    {
        var takeover = false;
        while (true)
        {
            var done = await lookup();
            if (done != null) return done;

            if (!await TryClaimAsync(key))
            {
                if (await DeleteIfStaleAsync(key))
                {
                    _logger.LogWarning("Taking over an abandoned claim {Key}", key);
                    takeover = true;
                    continue;
                }
                try
                {
                    await Task.Delay(PollEvery, _time, ct);
                }
                catch (OperationCanceledException)
                {
                    throw new StudioException(503, "Your request is still being processed, please retry shortly.");
                }
                continue;
            }

            var release = true;
            try
            {
                done = await lookup();
                if (done != null)
                {
                    release = false;
                    return done;
                }

                T? result = null;
                if (takeover)
                    result = await TryReconcileAsync(reconcile);

                if (result == null)
                {
                    try
                    {
                        result = await write(ct);
                    }
                    catch (Exception ex) when (IsUnknownOutcome(ex))
                    {
                        _logger.LogWarning("Write for {Key} has an unknown outcome ({Type}); reconciling", key, ex.GetType().Name);
                        try
                        {
                            result = await TryReconcileAsync(reconcile);
                        }
                        catch (Exception)
                        {
                            release = false; // still unknown: keep the claim; a later request settles it
                            throw new StudioException(503, "The studio did not confirm the request yet, please retry shortly.", ex);
                        }
                        if (result == null)
                            throw new StudioException(503, "The studio did not confirm the request; nothing was recorded, please try again.", ex);
                    }
                    catch (Exception ex) when (ex is not StudioException && ex is not OperationCanceledException)
                    {
                        throw _gateway.Translate(ex);
                    }
                }

                release = false; // the provider acted: the claim stays whatever happens to the record below
                await persist(result);
                return result;
            }
            finally
            {
                if (release) await ReleaseAsync(key);
            }
        }
    }

    private static bool IsUnknownOutcome(Exception ex) => ex switch
    {
        SdkConnectionException => true,          // includes SdkTimeoutException
        OperationCanceledException => true,
        UnknownOutcomeException => true,
        ResponseDeserializationException r => (int)r.StatusCode is >= 200 and < 300,
        _ => false,
    };

    /// <summary>Reconcile with a budget of its own: the call's token may be the thing that just expired.</summary>
    private async Task<T?> TryReconcileAsync<T>(Func<CancellationToken, Task<T?>> reconcile) where T : class
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            return await reconcile(cts.Token);
        }
        catch (StudioException) { throw; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw _gateway.Translate(ex);
        }
    }

    private async Task<bool> TryClaimAsync(string key)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        db.StudioClaims.Add(new StudioClaim { Key = key, CreatedUtc = _time.GetUtcNow().UtcDateTime });
        try
        {
            await db.SaveChangesAsync(CancellationToken.None);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Refused as a duplicate only if the claim really exists; anything else is a real failure.
            using var check = _scopes.CreateScope();
            var db2 = check.ServiceProvider.GetRequiredService<CatalogContext>();
            if (await db2.StudioClaims.AsNoTracking().AnyAsync(c => c.Key == key))
                return false;
            throw;
        }
    }

    private async Task<bool> DeleteIfStaleAsync(string key)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var claim = await db.StudioClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (claim == null) return true; // released meanwhile: claim it ourselves
        if (_time.GetUtcNow().UtcDateTime - claim.CreatedUtc < StaleAfter) return false;
        db.StudioClaims.Remove(claim);
        try
        {
            await db.SaveChangesAsync(CancellationToken.None);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    public async Task ReleaseAsync(string key)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var claim = await db.StudioClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (claim == null) return;
        db.StudioClaims.Remove(claim);
        try { await db.SaveChangesAsync(CancellationToken.None); }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

// Claims, call wrappers and error mapping.
public partial class BillingService
{
    private static string? Errs(ErrorListResponse1? l) => l?.Errors is { Count: > 0 } e ? string.Join("; ", e) : null;

    // ------------------------------------------------- claims (duplicate guard)

    /// <summary>
    /// Claim before the SDK call: the primary key refuses a second caller before it reaches Maxio.
    /// A claim whose holder crashed expires, so one failure never blocks the write forever.
    /// </summary>
    private async Task<Claim> ClaimAsync(string key, string conflictMessage)
    {
        var cutoff = DateTime.UtcNow - ClaimExpiry;
        var stale = await _db.MaxioWriteClaims.Where(c => c.Key == key && c.ClaimedAtUtc < cutoff).ToListAsync();
        if (stale.Count > 0)
        {
            _db.MaxioWriteClaims.RemoveRange(stale);
            try { await _db.SaveChangesAsync(); }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException) { _db.ChangeTracker.Clear(); }
        }

        try
        {
            _db.MaxioWriteClaims.Add(new MaxioWriteClaim { Key = key, ClaimedAtUtc = DateTime.UtcNow });
            await _db.SaveChangesAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Whatever the store raises for a refused duplicate key (DbUpdateException on SQL Server,
            // an ArgumentException from the in-memory provider): the second caller is turned away.
            _db.ChangeTracker.Clear();
            throw new BillingException(409, conflictMessage, ex);
        }
        return new Claim(_db, key);
    }

    private sealed class Claim : IAsyncDisposable
    {
        private readonly CatalogContext _db;
        private readonly string _key;
        public Claim(CatalogContext db, string key) { _db = db; _key = key; }

        public async ValueTask DisposeAsync()
        {
            try
            {
                var row = await _db.MaxioWriteClaims.FindAsync(_key);
                if (row is not null)
                {
                    _db.MaxioWriteClaims.Remove(row);
                    await _db.SaveChangesAsync();
                }
            }
            catch (Exception)
            {
                // the expiry reclaims it
            }
        }
    }

    // ----------------------------------------------------- call + error mapping

    /// <summary>Bounds the whole endpoint sequence and turns SDK failures into BillingExceptions.</summary>
    private async Task<T> Run<T>(Func<CancellationToken, Task<T>> body, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (BillingException)
        {
            throw;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing provider did not answer in time.");
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Translate(ex);
        }
    }

    private async Task<T> CallB<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (ApiException<RawError> ex) { throw MapStatus((int)ex.StatusCode, SafeText(ex.Error), ex); }
    }

    private async Task<T> CallA<T, TError>(Func<Task<T>> call, Func<TError, string?> reason, bool conflictOn422 = false)
        where TError : class
    {
        try { return await call(); }
        catch (ApiException<TError> ex)
        {
            var status = (int)ex.StatusCode;
            var text = reason(ex.Error);
            if (conflictOn422 && status == 422) status = 409;
            throw MapStatus(status, text, ex);
        }
    }

    private static string? SafeText(RawError e)
    {
        try { return e.ReadAsString(); } catch { return null; }
    }

    private BillingException MapStatus(int status, string? reason, Exception ex)
    {
        var detail = string.IsNullOrWhiteSpace(reason) ? null : (reason.Length > 500 ? reason[..500] : reason);
        _logger.LogWarning("Maxio answered {Status}: {Reason}", status, detail ?? "(no detail)");
        return status switch
        {
            401 or 403 => new BillingException(502, "The billing provider is unavailable.", ex),
            429 => new BillingException(503, "The billing provider is busy; try again shortly.", ex),
            >= 400 and < 500 => new BillingException(status, detail ?? $"The billing provider refused the request (HTTP {status}).", ex),
            _ => new BillingException(502, "The billing provider failed to process the request.", ex),
        };
    }

    private BillingException Translate(Exception ex)
    {
        switch (ex)
        {
            case SdkTimeoutException:
                _logger.LogError(ex, "Maxio call timed out");
                return new BillingException(504, "The billing provider did not answer in time.", ex);
            case SdkConnectionException:
                _logger.LogError(ex, "Maxio unreachable");
                return new BillingException(502, "The billing provider is unreachable.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials unusable");
                return new BillingException(502, "The billing provider is unavailable.", ex);
            case ResponseDeserializationException rd:
                _logger.LogError(ex, "Maxio returned an unreadable body ({Status})", (int)rd.StatusCode);
                return new BillingException(502, "The billing provider returned a response that could not be processed.", ex);
            case ApiException api:
                return MapStatus((int)api.StatusCode, null, ex);
            default:
                _logger.LogError(ex, "Maxio call failed");
                return new BillingException(502, "The billing provider failed.", ex);
        }
    }

    /// <summary>
    /// A write whose connection failed may still have landed: re-read provider state to settle it.
    /// <paramref name="reread"/> returns the applied result, or null when the write did not happen.
    /// </summary>
    private async Task<T> Settle<T>(Func<Task<T>> write, Func<Task<T?>> reread) where T : class
    {
        try
        {
            return await write();
        }
        catch (SdkConnectionException ex)
        {
            T? found;
            try
            {
                found = await reread();
            }
            catch (Exception rex) when (rex is SdkException)
            {
                _logger.LogError(ex, "Maxio write outcome unknown (re-read failed: {Reread})", rex.Message);
                throw new BillingException(502, "The outcome of the request is unknown; check the subscription before retrying.", ex);
            }
            if (found is not null)
            {
                _logger.LogWarning(ex, "Maxio write connection failed but the change is in place");
                return found;
            }
            throw new BillingException(502, "The request was not applied because the billing provider was unreachable; it is safe to retry.", ex);
        }
    }
}

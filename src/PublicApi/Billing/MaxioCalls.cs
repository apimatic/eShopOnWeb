using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one ladder that turns every SDK failure into a <see cref="BillingException"/>, and the claim store
/// taken before each Maxio write.
/// </summary>
public class MaxioCalls
{
    private static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(2);

    private readonly CatalogContext _db;
    private readonly ILogger<MaxioCalls> _logger;

    public MaxioCalls(CatalogContext db, ILogger<MaxioCalls> logger)
    {
        _db = db;
        _logger = logger;
    }

    // ---- error text helpers (read inside the per-operation lambdas, where the concrete error type is known) ----

    public static string Raw(ApiError error) =>
        error.TryGetRawError(out var raw) ? SafeString(raw) : "Maxio refused the request.";

    public static string SafeString(RawError raw)
    {
        try { return raw.ReadAsString(); } catch { return "Maxio refused the request."; }
    }

    public static string J(object body) => JsonSerializer.Serialize(body, body.GetType());

    private static int CallerStatus(int maxio) => maxio switch
    {
        401 or 403 => 502,
        429 => 503,
        >= 400 and < 500 => maxio,
        _ => 502,
    };

    private BillingException Refusal(int maxioStatus, string detail, Exception ex)
    {
        if (maxioStatus is 401 or 403)
            _logger.LogError("Maxio rejected our credentials ({Status})", maxioStatus);
        var status = CallerStatus(maxioStatus);
        var reason = status is 502 or 503 ? "The billing system is unavailable." : detail;
        return new BillingException(status, reason, maxioStatus, ex);
    }

    private BillingException Transport(Exception ex)
    {
        _logger.LogError(ex, "Maxio call failed without a usable answer");
        return ex switch
        {
            SdkTimeoutException => new BillingException(504, "The billing system did not answer in time.", 0, ex) { OutcomeUnknown = true },
            AuthSchemeException => new BillingException(502, "The billing system credentials are not usable.", 0, ex),
            ResponseDeserializationException rde when (int)rde.StatusCode < 300 =>
                new BillingException(502, "The billing system returned a response that could not be processed.", (int)rde.StatusCode, ex) { OutcomeUnknown = true },
            ResponseDeserializationException rde => Refusal((int)rde.StatusCode, "The billing system refused the request.", ex),
            _ => new BillingException(502, "The billing system is unreachable.", 0, ex) { OutcomeUnknown = true },
        };
    }

    /// <summary>Call an operation whose error is a typed <typeparamref name="TError"/> (Case A).</summary>
    public async Task<T> Typed<T, TError>(Func<Task<T>> call, Func<TError, string> describe) where TError : ApiError
    {
        try { return await call(); }
        catch (ApiException<TError> ex)
        {
            _logger.LogWarning("Maxio refused with {Status}", (int)ex.StatusCode);
            throw Refusal((int)ex.StatusCode, describe(ex.Error), ex);
        }
        catch (SdkException ex) { throw Transport(ex); }
    }

    /// <summary>Call an operation whose error is a <see cref="RawError"/> (Case B).</summary>
    public async Task<T> Raw<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (ApiException<RawError> ex)
        {
            _logger.LogWarning("Maxio refused with {Status}", (int)ex.StatusCode);
            throw Refusal((int)ex.StatusCode, SafeString(ex.Error), ex);
        }
        catch (SdkException ex) { throw Transport(ex); }
    }

    // ---- claims ----

    /// <summary>
    /// Takes the claim before the Maxio write. The primary key refuses a second claim; the store's refusal is
    /// caught here and answered as <see cref="DuplicateException"/> (409).
    /// </summary>
    public async Task<ClaimHandle> Claim(string key, string? reference, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                _db.MaxioClaims.Add(new MaxioClaim { ClaimKey = key, Reference = reference });
                await _db.SaveChangesAsync(ct);
                return new ClaimHandle(this, key);
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
            {
                _db.ChangeTracker.Clear();
                // A claim left behind by a crash is expired, not allowed to block forever.
                var old = await _db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ClaimKey == key, ct);
                if (attempt == 0 && old != null && DateTime.UtcNow - old.ClaimedAtUtc > StaleClaim)
                {
                    await Release(key);
                    continue;
                }
                throw new DuplicateException("Another request for the same operation is already being processed.");
            }
        }
        throw new DuplicateException("Another request for the same operation is already being processed.");
    }

    internal async Task Release(string key)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var row = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.ClaimKey == key);
            if (row != null)
            {
                _db.MaxioClaims.Remove(row);
                await _db.SaveChangesAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not release claim {Claim}", key);
        }
    }

    internal async Task MarkUnknown(string key)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var row = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.ClaimKey == key);
            if (row != null)
            {
                row.Status = "Unknown";
                await _db.SaveChangesAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not mark claim {Claim} unknown", key);
        }
    }
}

public sealed class ClaimHandle
{
    private readonly MaxioCalls _owner;
    private readonly string _key;
    public ClaimHandle(MaxioCalls owner, string key) { _owner = owner; _key = key; }
    public Task Release() => _owner.Release(_key);
    public Task Unknown() => _owner.MarkUnknown(_key);
}

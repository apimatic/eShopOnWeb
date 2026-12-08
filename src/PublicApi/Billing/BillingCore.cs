using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The plumbing every billing call goes through: one deadline per request, SDK-failure translation
/// into 4xx/5xx answers with a reason, and the claim -> SDK call -> settle order for writes.
/// </summary>
public abstract class BillingCore
{
    protected static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);
    protected static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(2);

    protected readonly CatalogContext Db;
    protected readonly ILogger Log;

    protected BillingCore(CatalogContext db, ILogger log)
    {
        Db = db;
        Log = log;
    }

    /// <summary>Deadline over every SDK call of one request, re-reads included.</summary>
    protected static CancellationTokenSource Deadline(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        return cts;
    }

    // ---------- reads ----------

    protected async Task<T> Read<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        try
        {
            return await call(ct);
        }
        catch (Exception e) when (e is not BillingException)
        {
            throw Translate(e);
        }
    }

    /// <summary>A read where a Maxio 404 means "not there" (null) rather than an error.</summary>
    protected async Task<T?> ReadOrNull<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct) where T : class
    {
        try
        {
            return await call(ct);
        }
        catch (ApiException e) when (e is not ResponseDeserializationException && e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception e) when (e is not BillingException)
        {
            throw Translate(e);
        }
    }

    // ---------- writes ----------

    /// <summary>
    /// claim -> SDK call -> record the result. The claim's string primary key refuses a second concurrent caller
    /// before Maxio is reached. When the outcome is ambiguous the same deadline is used to re-read and settle it;
    /// otherwise the claim stays "Unknown" and the caller gets a 5xx, never a success.
    /// </summary>
    protected async Task<T> Write<T>(
        string key,
        string? reference,
        Func<CancellationToken, Task<T>> call,
        Func<string?, CancellationToken, Task<T?>> reconcile,
        CancellationToken ct) where T : class
    {
        if (!await TryClaim(key, reference))
        {
            var existing = await Db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key);
            if (existing != null && existing.State != "Unknown" && DateTime.UtcNow - existing.CreatedUtc < StaleClaim)
                throw new BillingException(409, "The same operation is already in progress.");

            if (existing != null)
            {
                // Earlier outcome never settled (or the process died): reconcile before proceeding.
                T? settled;
                try
                {
                    settled = await reconcile(existing.Reference, ct);
                }
                catch (Exception e) when (e is not BillingException)
                {
                    throw Translate(e);
                }
                await Release(key);
                if (settled != null) return settled;
            }
            if (!await TryClaim(key, reference))
                throw new BillingException(409, "The same operation is already in progress.");
        }

        try
        {
            var result = await call(ct);
            await Release(key);
            return result;
        }
        catch (Exception e) when (IsAmbiguous(e))
        {
            try
            {
                var found = await reconcile(reference, ct);
                if (found != null)
                {
                    await Release(key);
                    Log.LogWarning("Maxio write {Key} had an ambiguous outcome ({Kind}); a re-read shows it was applied.", key, e.GetType().Name);
                    return found;
                }
            }
            catch (Exception)
            {
                // the re-read failed too: still unknown
            }
            await MarkUnknown(key);
            Log.LogError("Maxio write {Key} has an unsettled outcome ({Kind}).", key, e.GetType().Name);
            var status = e is SdkTimeoutException or OperationCanceledException ? 504 : 502;
            throw new BillingException(status, "The billing provider did not confirm the change; its outcome is unknown. Re-check the subscription before retrying.", e);
        }
        catch (Exception e) when (e is not BillingException)
        {
            await Release(key);   // Maxio refused the call: the claim goes
            throw Translate(e);
        }
    }

    private static bool IsAmbiguous(Exception e) => e switch
    {
        SdkConnectionException => true,           // includes SdkTimeoutException
        OperationCanceledException => true,
        ResponseDeserializationException r => (int)r.StatusCode is >= 200 and < 300 or >= 500,
        ApiException a => (int)a.StatusCode >= 500,
        _ => false
    };

    private async Task<bool> TryClaim(string key, string? reference)
    {
        var claim = new MaxioClaim { Key = key, State = "InFlight", Reference = reference, CreatedUtc = DateTime.UtcNow };
        Db.MaxioClaims.Add(claim);
        try
        {
            await Db.SaveChangesAsync(CancellationToken.None);
            return true;
        }
        catch (Exception e) when (e is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            Db.Entry(claim).State = EntityState.Detached;
            var exists = await Db.MaxioClaims.AsNoTracking().AnyAsync(c => c.Key == key);
            if (exists) return false;   // the primary key refused the second claim
            throw;
        }
    }

    private async Task Release(string key)
    {
        var c = await Db.MaxioClaims.FirstOrDefaultAsync(x => x.Key == key);
        if (c == null) return;
        Db.MaxioClaims.Remove(c);
        await Db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task MarkUnknown(string key)
    {
        var c = await Db.MaxioClaims.FirstOrDefaultAsync(x => x.Key == key);
        if (c == null) return;
        c.State = "Unknown";
        await Db.SaveChangesAsync(CancellationToken.None);
    }

    // ---------- translation ----------

    protected BillingException Translate(Exception e)
    {
        switch (e)
        {
            case ResponseDeserializationException r:
                Log.LogWarning("Maxio answered {Status} with an unreadable body ({Target}).", (int)r.StatusCode, r.TargetType.Name);
                return new BillingException(502, "The billing provider returned a response that could not be processed.", e);
            case ApiException a:
            {
                var text = Describe(a);
                Log.LogWarning("Maxio refused a call with {Status}: {Text}", (int)a.StatusCode, text);
                var s = (int)a.StatusCode;
                if (s == 404) return new BillingException(404, "The billing provider does not know that resource.", e);
                if (s is 401 or 403) return new BillingException(502, "The billing provider is unavailable.", e);
                if (s == 429) return new BillingException(503, "The billing provider is busy, try again shortly.", e);
                if (s is >= 400 and < 500) return new BillingException(s == 400 ? 400 : 422, "The billing provider refused the request: " + text, e);
                return new BillingException(502, "The billing provider failed.", e);
            }
            case SdkTimeoutException:
                return new BillingException(504, "The billing provider did not answer in time.", e);
            case SdkConnectionException:
                return new BillingException(502, "The billing provider is unreachable.", e);
            case AuthSchemeException:
                return new BillingException(502, "The billing provider credentials are missing or rejected.", e);
            case OperationCanceledException:
                return new BillingException(504, "The request was cancelled or ran out of time.", e);
            default:
                return new BillingException(500, "Unexpected billing error.", e);
        }
    }

    private static string Describe(ApiException a)
    {
        static string Join(System.Collections.Generic.IEnumerable<string> l) => string.Join("; ", l);
        string? text = a switch
        {
            ApiException<RawError> r => Trim(r.Error.ReadAsString()),
            ApiException<CreateSubscriptionError> x => x.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : Raw(x.Error),
            ApiException<UpdateSubscriptionError> x => x.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : Raw(x.Error),
            ApiException<PauseSubscriptionError> x => x.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : Raw(x.Error),
            ApiException<ResumeSubscriptionError> x => x.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : Raw(x.Error),
            ApiException<ReactivateSubscriptionError> x => x.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : Raw(x.Error),
            ApiException<CreateProductError> x => x.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : Raw(x.Error),
            ApiException<CreateProductFamilyError> x => x.Error.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : Raw(x.Error),
            ApiException<CreateCustomerError> x => x.Error.TryGetCustomerErrorResponse1(out var c) ? Trim(System.Text.Json.JsonSerializer.Serialize(c.Errors)) : Raw(x.Error),
            ApiException<CreateProductCurrencyPricesError> x => x.Error.TryGetErrorArrayMapResponse1(out var m) ? Trim(System.Text.Json.JsonSerializer.Serialize(m.Errors)) : Raw(x.Error),
            ApiException<CancelSubscriptionError> x => x.Error.TryGetCancelSubscriptionErrorResponse(out var c) ? Trim(System.Text.Json.JsonSerializer.Serialize(c)) : Raw(x.Error),
            _ => null
        };
        return string.IsNullOrWhiteSpace(text) ? $"HTTP {(int)a.StatusCode}" : text;
    }

    private static string? Raw(ApiError e) => e.TryGetRawError(out var r) ? Trim(r.ReadAsString()) : null;

    private static string? Trim(string? s) => s is { Length: > 500 } ? s[..500] : s;
}

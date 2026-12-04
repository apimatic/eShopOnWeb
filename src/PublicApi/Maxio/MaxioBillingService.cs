using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// All calls to Maxio. Every public method is bounded by one total budget, passes every write through an
/// in-flight claim (claim -> SDK call -> release) and settles unknown outcomes by re-reading Maxio.
/// </summary>
public partial class MaxioBillingService
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ClaimStaleAfter = TimeSpan.FromMinutes(5);
    private static readonly SemaphoreSlim Concurrency = new(4); // Maxio queues more than 4 concurrent calls per site
    private const int PER_PAGE = 200;
    private const int MAX_PAGES = 50;
    private static readonly RequestOptions NoRetries = new() { MaxRetries = 0 };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, CatalogContext db,
        IReadRepository<CatalogBrand> brands, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _db = db;
        _brands = brands;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plumbing

    private static string? ErrBody<T>(T error) where T : ApiError =>
        error.TryGetRawError(out var r) ? r.ReadAsString() : null;

    private static bool Is(SubscriptionState? s, params SubscriptionState[] any) => s != null && any.Any(a => a == s);

    /// <summary>claim -> SDK call -> read back; an unknown outcome is settled by re-reading the subscription.</summary>
    private Task<SubscriptionDto> WriteSub(int id, string claimKind,
        Func<Task<SubscriptionResponse>> call, Func<Subscription, bool> done, CancellationToken ct) =>
        WithClaim($"{claimKind}:{id}", async () =>
        {
            Subscription result;
            try
            {
                var response = await call();
                result = response.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
            }
            catch (UnknownOutcomeException ex)
            {
                var fresh = await ReadSub(id, ct);
                if (!done(fresh))
                {
                    throw new UnknownOutcomeException(ex);
                }

                result = fresh;
            }

            if (!done(result))
            {
                result = await ReadSub(id, ct); // the answer does not show the change: read what Maxio holds
            }

            return await ToDto(result, ct);
        });

    private async Task<T> WithClaim<T>(string key, Func<Task<T>> work)
    {
        await Claim(key);
        try
        {
            return await work();
        }
        finally
        {
            await Release(key);
        }
    }

    private async Task Claim(string key)
    {
        var existing = await _db.MaxioClaims.FindAsync(key);
        if (existing != null && existing.ClaimedAtUtc < DateTime.UtcNow - ClaimStaleAfter)
        {
            _db.MaxioClaims.Remove(existing);
            await _db.SaveChangesAsync();
        }

        try
        {
            _db.MaxioClaims.Add(new MaxioClaim(key, DateTime.UtcNow));
            await _db.SaveChangesAsync();
        }
        catch (Exception e) when (e is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.ChangeTracker.Clear();
            throw new BillingException(409, "The same request is already in progress.", e);
        }
    }

    private async Task Release(string key)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var claim = await _db.MaxioClaims.FindAsync(key);
            if (claim != null)
            {
                _db.MaxioClaims.Remove(claim);
                await _db.SaveChangesAsync();
            }
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Could not release claim {Key}; it expires on its own", key);
        }
    }

    /// <summary>One total budget for a whole request, however many Maxio calls it makes.</summary>
    private async Task<T> Run<T>(Func<CancellationToken, Task<T>> work, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new BillingException(504, "Billing did not answer in time.");
        }
    }

    private Task<T> Call<T>(Func<Task<T>> call) => CallCore(call, null);

    private Task<T> Call<T, TError>(Func<Task<T>> call, Func<TError, string?> detail) where TError : ApiError =>
        CallCore(call, ex => ex is ApiException<TError> typed ? detail(typed.Error) : null);

    /// <summary>The one place SDK failures become the caller's status and reason.</summary>
    private async Task<T> CallCore<T>(Func<Task<T>> call, Func<ApiException, string?>? detail)
    {
        await Concurrency.WaitAsync();
        try
        {
            return await call();
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio answered with a body we could not read");
            throw new BillingException(502, "Billing returned an answer that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            string? reason = null;
            if (ex is ApiException<RawError> raw)
            {
                reason = Shorten(raw.Error.ReadAsString());
            }
            else
            {
                try { reason = Shorten(detail?.Invoke(ex)); } catch (Exception) { /* keep the generic reason */ }
            }

            var status = (int)ex.StatusCode;
            _logger.LogWarning("Maxio refused {Method} with {Status}: {Reason}", ex.Method, status, reason);
            throw status switch
            {
                404 => new BillingException(404, "Maxio does not know that resource.", ex),
                401 or 403 => new BillingException(502, "Billing is temporarily unavailable.", ex),
                429 => new BillingException(503, "Billing is busy; try again shortly.", ex),
                >= 400 and < 500 => new BillingException(status == 422 ? 422 : 409,
                    $"Maxio refused the request: {reason ?? ex.StatusCode.ToString()}", ex),
                _ => new BillingException(502, "Billing is temporarily unavailable.", ex),
            };
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio unreachable or silent");
            throw new UnknownOutcomeException(ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or unusable");
            throw new BillingException(502, "Billing is temporarily unavailable.", ex);
        }
        finally
        {
            Concurrency.Release();
        }
    }

    private static string? Shorten(string? s) => s == null ? null : (s.Length > 300 ? s[..300] : s);
}

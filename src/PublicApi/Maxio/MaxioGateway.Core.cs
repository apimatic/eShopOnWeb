using System;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

// Plumbing shared by every gateway operation: whole-request budget, claims, SDK failure translation.
public partial class MaxioGateway
{
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan StaleClaimAge = TimeSpan.FromMinutes(5);

    private static CancellationTokenSource Budget(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(RequestBudget);
        return cts;
    }

    // ---- claims: the primary key of MaxioWriteClaim rejects the second claimant

    private async Task<bool> TryClaimAsync(string key, CancellationToken ct)
    {
        var existing = await _db.MaxioWriteClaims.FirstOrDefaultAsync(c => c.Key == key, ct);
        if (existing is not null)
        {
            if (DateTime.UtcNow - existing.ClaimedAtUtc <= StaleClaimAge) return false;
            // A claim that was never released (unknown outcome / crash) expires.
            _db.MaxioWriteClaims.Remove(existing);
            try { await _db.SaveChangesAsync(ct); }
            catch (DbUpdateException) { _db.ChangeTracker.Clear(); return false; }
        }

        var claim = new MaxioWriteClaim { Key = key, ClaimedAtUtc = DateTime.UtcNow };
        _db.MaxioWriteClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    private async Task ReleaseClaimAsync(string key)
    {
        try
        {
            var claim = await _db.MaxioWriteClaims.FirstOrDefaultAsync(c => c.Key == key);
            if (claim is null) return;
            _db.MaxioWriteClaims.Remove(claim);
            await _db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release claim {ClaimKey}; it expires on its own.", key);
        }
    }

    // ---- the one place SDK failures are translated

    private async Task<T> Call<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct,
        Func<CancellationToken, Task<T?>>? reconcile = null) where T : class
    {
        try
        {
            return await call(ct);
        }
        catch (Exception ex) when (reconcile is not null && IsUnknownOutcome(ex))
        {
            _logger.LogError(ex, "Maxio write outcome unknown; re-reading to settle it.");
            try
            {
                using var settle = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var found = await reconcile(settle.Token);
                if (found is not null) return found;
            }
            catch (Exception reread)
            {
                _logger.LogError(reread, "Re-read after an unknown write outcome failed.");
            }
            throw new MaxioException(504, "Maxio did not confirm the request and its outcome could not be established; check before retrying.", ex) { OutcomeUnknown = true };
        }
        catch (Exception ex)
        {
            throw Translate(ex, ct);
        }
    }

    private static bool IsUnknownOutcome(Exception ex) =>
        ex is SdkConnectionException
        || (ex is ResponseDeserializationException d && (int)d.StatusCode is >= 200 and < 300);

    private Exception Translate(Exception ex, CancellationToken ct)
    {
        switch (ex)
        {
            case MaxioException m:
                return m;
            case OperationCanceledException when ct.IsCancellationRequested:
                // The 90 s request budget ran out (or the caller went away, in which case nobody reads this).
                return new MaxioException(504, "The billing system took too long to answer.", ex);
            case SdkTimeoutException:
                return new MaxioException(504, "The billing system took too long to answer.", ex);
            case SdkConnectionException:
                return new MaxioException(502, "The billing system could not be reached.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials are missing or unusable.");
                return new MaxioException(502, "The billing system rejected the application's credentials.", ex);
            case ApiException api:
                var status = (int)api.StatusCode;
                _logger.LogWarning("Maxio answered {Status} for {Method} {Uri}", status, api.Method, api.RequestUri);
                var detail = Detail(api);
                if (status == 404) return new MaxioException(404, "Not found in the billing system.", ex);
                if (status is 401 or 403) return new MaxioException(502, "The billing system rejected the application's credentials.", ex);
                if (status == 429) return new MaxioException(503, "The billing system is busy; try again shortly.", ex);
                if (status == 409) return new MaxioException(409, detail ?? "The billing system reports a conflict.", ex);
                if (status is >= 400 and < 500) return new MaxioException(422, detail ?? $"The billing system refused the request (HTTP {status}).", ex);
                return new MaxioException(502, "The billing system failed to process the request.", ex);
            default:
                return ex;
        }
    }

    /// <summary>The provider's own explanation, where the operation's typed error carries one.</summary>
    private static string? Detail(ApiException ex)
    {
        static string Join(ErrorListResponse1 l) => string.Join("; ", l.Errors);
        return ex switch
        {
            ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var l) => Join(l),
            ApiException<UpdateSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var l) => Join(l),
            ApiException<PauseSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var l) => Join(l),
            ApiException<ResumeSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var l) => Join(l),
            ApiException<ReactivateSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var l) => Join(l),
            ApiException<CreateProductError> e when e.Error.TryGetErrorListResponse1(out var l) => Join(l),
            ApiException<CreateProductFamilyError> e when e.Error.TryGetErrorListResponse1(out var l) => Join(l),
            _ => null
        };
    }
}

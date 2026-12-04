using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on top of Maxio (the billing system of record).
/// Core: budget, error translation and the claim/call/record helper.
/// </summary>
public partial class MaxioBillingService
{
    public const string CustomerReferencePrefix = "eshop:";
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ClaimPollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan StalePending = TimeSpan.FromMinutes(2);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly BillingClaimStore _claims;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _log;

    public MaxioBillingService(MaxioAdvancedBillingClient client, BillingClaimStore claims,
        IReadRepository<CatalogBrand> brands, UserManager<ApplicationUser> users, ILogger<MaxioBillingService> log)
    {
        _client = client;
        _claims = claims;
        _brands = brands;
        _users = users;
        _log = log;
    }

    public static string CustomerReference(string username) => CustomerReferencePrefix + username.Trim().ToLowerInvariant();

    // ---------------------------------------------------------------- budget

    /// <summary>One 60 s budget for the whole request, linked to the caller's own cancellation.</summary>
    public async Task<T> BoundedAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing provider did not answer in time; a repeat of the same request settles the outcome.")
            { OutcomeUnknown = true };
        }
    }

    // ---------------------------------------------------------------- error translation

    private static string? Joined(IEnumerable<string>? errors)
    {
        var list = errors?.Where(e => !string.IsNullOrWhiteSpace(e)).ToList();
        return list is { Count: > 0 } ? string.Join("; ", list) : null;
    }

    private static string Truncate(string s) => s.Length <= 300 ? s : s[..300];

    private void LogProviderHeaders(ApiException ex)
    {
        var ids = ex.Headers?.Where(h => h.Key.Contains("request", StringComparison.OrdinalIgnoreCase)
                                          || h.Key.Contains("id", StringComparison.OrdinalIgnoreCase))
                              .Select(h => $"{h.Key}={string.Join(",", h.Value)}").ToList();
        _log.LogWarning("Maxio answered {Status} for {Method} {Uri}; provider ids: {Ids}",
            (int)ex.StatusCode, ex.Method, ex.RequestUri?.AbsolutePath, ids is { Count: > 0 } ? string.Join(" ", ids) : "-");
    }

    private BillingException Translate(ApiException ex, string? reason)
    {
        LogProviderHeaders(ex);
        var status = (int)ex.StatusCode;
        if (status == 404) return new MaxioNotFoundException(reason ?? "Maxio could not find that resource.", ex);
        if (status is 401 or 403 or 429) return new BillingException(502, "The billing provider is unavailable.", ex);
        if (status >= 500) return new BillingException(502, "The billing provider failed to process the request.", ex) { OutcomeUnknown = true };
        return new BillingException(422, reason ?? $"Maxio rejected the request (HTTP {status}).", ex);
    }

    /// <summary>Calls Maxio for an operation whose errors are <c>ApiException&lt;RawError&gt;</c>.</summary>
    private Task<T> CallRaw<T>(Func<Task<T>> call) => Guard(async () =>
    {
        try { return await call(); }
        catch (ApiException<RawError> ex)
        {
            string? text = null;
            try { text = ex.Error.ReadAsString(); } catch { /* body not readable */ }
            throw Translate(ex, string.IsNullOrWhiteSpace(text) ? null : Truncate(text));
        }
    });

    /// <summary>Calls Maxio for an operation with a typed error; <paramref name="reason"/> reads the message off it.</summary>
    private Task<T> CallTyped<T, TError>(Func<Task<T>> call, Func<TError, string?> reason) where TError : ApiError => Guard(async () =>
    {
        try { return await call(); }
        catch (ApiException<TError> ex)
        {
            string? r = null;
            try { r = reason(ex.Error); } catch { /* ignore */ }
            if (r == null && ex.Error.TryGetRawError(out var raw))
            {
                try { r = Truncate(raw.ReadAsString()); } catch { /* ignore */ }
            }
            throw Translate(ex, r);
        }
    });

    private async Task<T> Guard<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (BillingException) { throw; }
        catch (ResponseDeserializationException ex)
        {
            var ok = (int)ex.StatusCode is >= 200 and < 300;
            _log.LogError(ex, "Maxio returned a body that could not be processed ({Status})", (int)ex.StatusCode);
            if (ok) throw new BillingException(502, "The billing provider returned a response that could not be processed.", ex) { OutcomeUnknown = true };
            throw Translate(ex, null);
        }
        catch (ApiException ex) { throw Translate(ex, null); }
        catch (SdkTimeoutException ex)
        {
            _log.LogError(ex, "Maxio did not answer within {Timeout}", ex.Timeout);
            throw new BillingException(504, "The billing provider did not answer in time.", ex) { OutcomeUnknown = true };
        }
        catch (SdkConnectionException ex)
        {
            _log.LogError(ex, "Maxio unreachable");
            throw new BillingException(502, "The billing provider is unreachable.", ex) { OutcomeUnknown = true };
        }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "Maxio credentials are missing or were refused");
            throw new BillingException(502, "The billing provider is unavailable.", ex);
        }
    }

    // ---------------------------------------------------------------- claim -> call -> record

    /// <summary>
    /// Takes the claim <paramref name="key"/>, runs <paramref name="act"/> (the one Maxio write, which returns the id of
    /// what it made or changed), records that id on the claim and answers with <paramref name="read"/> of it.
    /// A second caller for the same key waits for the first and gets the same answer.
    /// <paramref name="reconcile"/> re-reads Maxio when a write's outcome is unknown.
    /// </summary>
    private async Task<(T Value, bool Created)> ClaimedAsync<T>(string key,
        Func<CancellationToken, Task<long>> act,
        Func<long, CancellationToken, Task<T>> read,
        Func<CancellationToken, Task<long?>>? reconcile,
        CancellationToken ct)
    {
        while (true)
        {
            if (await _claims.TryClaimAsync(key, ct) == ClaimOutcome.Taken)
            {
                long id;
                try
                {
                    id = await act(ct);
                }
                catch (OperationCanceledException)
                {
                    throw; // the write may have been sent: the claim stays Pending and the next caller settles it
                }
                catch (BillingException ex) when (ex.OutcomeUnknown)
                {
                    long? found = null;
                    if (reconcile != null)
                    {
                        try { found = await reconcile(ct); }
                        catch (Exception inner) when (inner is not OperationCanceledException)
                        {
                            _log.LogWarning(inner, "Reconcile after an unknown outcome failed for {Key}", key);
                        }
                    }
                    if (found == null)
                    {
                        _log.LogError("Outcome of {Key} is unknown; claim left pending", key);
                        throw new BillingException(502, "The outcome of the request is unknown; a repeat of the same request settles it.", ex) { OutcomeUnknown = true };
                    }
                    id = found.Value;
                }
                catch
                {
                    await _claims.ReleaseAsync(key); // Maxio refused it (or it was never sent): the claim goes
                    throw;
                }
                await _claims.CompleteAsync(key, id, ct);
                return (await read(id, ct), true);
            }

            // Refused: somebody holds the claim. Wait for them, within the request budget.
            while (true)
            {
                var state = await _claims.GetAsync(key, ct);
                if (state == null) break; // released: take it ourselves
                if (state.Status == BillingClaim.Done && state.ResultId != null)
                    return (await read(state.ResultId.Value, ct), false);
                if (DateTimeOffset.UtcNow - state.CreatedAt > StalePending)
                {
                    // The holder never settled (crashed / unknown outcome): ask Maxio what happened.
                    long? found = reconcile == null ? null : await reconcile(ct);
                    if (found != null)
                    {
                        await _claims.CompleteAsync(key, found.Value, ct);
                        return (await read(found.Value, ct), false);
                    }
                    await _claims.ReleaseAsync(key);
                    break;
                }
                try { await Task.Delay(ClaimPollInterval, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw new BillingException(409, "The same request is still in progress; try again shortly.");
                }
            }
        }
    }
}

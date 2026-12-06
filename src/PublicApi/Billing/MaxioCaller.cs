using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one place SDK failures become <see cref="BillingException"/>s. Every endpoint flow goes through here, so the
/// same failure kind maps to the same 4xx/5xx everywhere, and the whole call is bounded by a single budget.
/// </summary>
public class MaxioCaller
{
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    /// <summary>Writes are never resent by the SDK: this application owns the single resend (remedies / unknown outcomes).</summary>
    public static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly IAppLogger<MaxioCaller> _logger;

    public MaxioCaller(IAppLogger<MaxioCaller> logger)
    {
        _logger = logger;
    }

    /// <summary>Runs a whole flow under one 60 s ceiling linked to the request's own cancellation.</summary>
    public async Task<T> Bounded<T>(CancellationToken requestAborted, Func<CancellationToken, Task<T>> flow)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await flow(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new BillingException(504, "Billing did not answer in time.");
        }
    }

    /// <summary>A read: no remedy, no unknown-outcome settlement.</summary>
    public Task<T> Read<T, TError>(string operation, Func<Task<T>> call, Func<TError, string?>? detail = null)
        where T : class
        => Call<T, TError>(operation, call, detail, null, null);

    /// <summary>
    /// A write. <paramref name="remedy"/> turns a 4xx refusal whose meaning is known into what the caller asked for
    /// (returns null when it does not apply); <paramref name="reread"/> settles an unknown outcome after a
    /// transport failure (returns null when the provider shows the write did not land).
    /// </summary>
    public Task<T> Write<T, TError>(string operation, Func<Task<T>> call,
        Func<TError, string?>? detail = null,
        Func<ApiException<TError>, Task<T?>>? remedy = null,
        Func<Task<T?>>? reread = null)
        where T : class
        => Call(operation, call, detail, remedy, reread);

    private async Task<T> Call<T, TError>(string operation, Func<Task<T>> call,
        Func<TError, string?>? detail,
        Func<ApiException<TError>, Task<T?>>? remedy,
        Func<Task<T?>>? reread)
        where T : class
    {
        try
        {
            return await call();
        }
        catch (ApiException<TError> ex)
        {
            if (remedy != null && (int)ex.StatusCode is >= 400 and < 500)
            {
                var settled = await RemedyAsync(operation, ex, remedy);
                if (settled != null) return settled;
            }
            throw MapApi(operation, ex, ex.Error is RawError raw ? RawText(raw) : detail?.Invoke(ex.Error));
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogWarning($"Maxio {operation}: unreadable response (HTTP {(int)ex.StatusCode}).");
            // An unreadable success body means the outcome is unknown; an unreadable error body keeps its 4xx.
            if ((int)ex.StatusCode is >= 200 and < 300 && reread != null)
            {
                var found = await TryRereadAsync(operation, reread);
                if (found != null) return found;
            }
            throw new BillingException(MapStatus(ex.StatusCode), "Billing returned a response that could not be processed.");
        }
        catch (SdkConnectionException ex) // includes SdkTimeoutException
        {
            _logger.LogWarning($"Maxio {operation}: no usable response ({ex.GetType().Name}).");
            if (reread != null)
            {
                var found = await TryRereadAsync(operation, reread);
                if (found != null) return found;
                throw new BillingException(502, "Billing did not confirm the request; its outcome is unknown. Check before retrying.");
            }
            throw new BillingException(ex is SdkTimeoutException ? 504 : 502, "Billing is unreachable.");
        }
        catch (AuthSchemeException)
        {
            _logger.LogWarning($"Maxio {operation}: credentials missing or unusable.");
            throw new BillingException(502, "Billing is not configured correctly.");
        }
    }

    private async Task<T?> RemedyAsync<T, TError>(string operation, ApiException<TError> ex, Func<ApiException<TError>, Task<T?>> remedy)
        where T : class
    {
        try
        {
            return await remedy(ex);
        }
        catch (BillingException)
        {
            throw;
        }
        catch (ApiException inner)
        {
            throw MapApi(operation + " (remedy)", inner, null);
        }
        catch (SdkException)
        {
            throw new BillingException(502, "Billing is unreachable.");
        }
    }

    private async Task<T?> TryRereadAsync<T>(string operation, Func<Task<T?>> reread) where T : class
    {
        try
        {
            return await reread();
        }
        catch (BillingException)
        {
            _logger.LogWarning($"Maxio {operation}: re-read after unknown outcome did not settle it.");
            return null;
        }
    }

    private BillingException MapApi(string operation, ApiException ex, string? detail)
    {
        var status = (int)ex.StatusCode;
        _logger.LogWarning($"Maxio {operation} refused: HTTP {status}. {Truncate(detail)?.Replace("{", "{{").Replace("}", "}}")}");
        var reason = string.IsNullOrWhiteSpace(detail) ? $"Billing refused the request (HTTP {status})." : Truncate(detail)!;
        return new BillingException(MapStatus(ex.StatusCode), reason);
    }

    /// <summary>401/403 are OUR credentials and 5xx an unknown: neither is the caller's fault.</summary>
    private static int MapStatus(HttpStatusCode status) => (int)status switch
    {
        401 or 403 => 502,
        429 => 429,
        >= 400 and < 500 => (int)status,
        _ => 502,
    };

    private static string RawText(RawError raw)
    {
        try { return raw.ReadAsString(); } catch { return string.Empty; }
    }

    private static string? Truncate(string? s) => s is { Length: > 400 } ? s[..400] : s;

    public static string? Join(System.Collections.Generic.IReadOnlyList<string>? errors)
        => errors == null || errors.Count == 0 ? null : string.Join("; ", errors.Where(e => !string.IsNullOrWhiteSpace(e)));
}

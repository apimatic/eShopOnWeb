using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The one place where SDK failures become <see cref="MaxioException"/>s (caller-safe, with a status) and where
/// every Maxio call gets its total time budget.
/// </summary>
public static class MaxioGateway
{
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    public static readonly RequestOptions Write = new() { MaxRetries = 0 };
    public static readonly RequestOptions Read = new() { MaxRetries = 1 };

    public static string Reasons(ErrorListResponse1? list) =>
        list?.Errors is { Count: > 0 } e ? string.Join("; ", e) : "Maxio rejected the request.";

    public static string RawReason(ApiError e) =>
        e.TryGetRawError(out var raw) ? Trim(raw.ReadAsString()) : "Maxio rejected the request.";

    private static string Trim(string? s) =>
        string.IsNullOrWhiteSpace(s) ? "Maxio rejected the request." : (s.Length > 300 ? s[..300] : s);

    /// <summary>Case B operation (RawError).</summary>
    public static async Task<T> Raw<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct, ILogger? log = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await call(cts.Token);
        }
        catch (ApiException<RawError> ex)
        {
            throw Map((int)ex.StatusCode, Trim(ex.Error.ReadAsString()), ex, log);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new MaxioException(504, "The billing provider did not answer in time.", ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not MaxioException)
        {
            throw Translate(ex, log);
        }
    }

    /// <summary>Case A operation (typed error); <paramref name="reason"/> reads the typed body.</summary>
    public static async Task<T> Typed<T, TError>(Func<CancellationToken, Task<T>> call, Func<TError, string> reason,
        CancellationToken ct, ILogger? log = null) where TError : ApiError
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await call(cts.Token);
        }
        catch (ApiException<TError> ex)
        {
            throw Map((int)ex.StatusCode, reason(ex.Error), ex, log);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new MaxioException(504, "The billing provider did not answer in time.", ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not MaxioException)
        {
            throw Translate(ex, log);
        }
    }

    /// <summary>True when the failure is a Maxio answer with this status (use for "not found" probes).</summary>
    public static bool IsStatus(MaxioException ex, int status) => ex.StatusCode == status;

    private static MaxioException Map(int status, string reason, Exception ex, ILogger? log)
    {
        log?.LogWarning("Maxio answered {Status}: {Reason}", status, reason);
        return status switch
        {
            404 => new MaxioException(404, reason, ex),
            // our credentials / our quota: not the caller's problem
            401 or 403 => new MaxioException(502, "Billing provider is unavailable.", ex),
            429 => new MaxioException(503, "Billing provider is busy, try again later.", ex),
            >= 400 and < 500 => new MaxioException(status == 400 ? 400 : 422, reason, ex),
            _ => new MaxioException(502, "Billing provider failed to process the request.", ex),
        };
    }

    private static MaxioException Translate(Exception ex, ILogger? log)
    {
        switch (ex)
        {
            case ResponseDeserializationException rd:
                log?.LogError(rd, "Maxio response could not be processed ({Status})", (int)rd.StatusCode);
                return new MaxioException((int)rd.StatusCode is >= 400 and < 500 ? 422 : 502,
                    "The billing provider returned a response that could not be processed.", ex);
            case ApiException api:
                log?.LogError(api, "Maxio error {Status}", (int)api.StatusCode);
                return Map((int)api.StatusCode, "Maxio rejected the request.", ex, log);
            case SdkTimeoutException:
                return new MaxioException(504, "The billing provider did not answer in time.", ex);
            case SdkConnectionException:
                return new MaxioException(503, "The billing provider is unreachable.", ex);
            case AuthSchemeException:
                log?.LogError(ex, "Maxio credentials missing or rejected");
                return new MaxioException(502, "Billing provider credentials are not usable.", ex);
            case OperationCanceledException:
                return new MaxioException(504, "The billing provider did not answer in time.", ex);
            default:
                log?.LogError(ex, "Unexpected failure calling Maxio");
                return new MaxioException(502, "Unexpected failure calling the billing provider.", ex);
        }
    }

    /// <summary>True for a transport failure on a write: the write may still have landed.</summary>
    public static bool IsUnknownOutcome(MaxioException ex) =>
        ex.InnerException is SdkConnectionException || (ex.InnerException is MaxioException m && IsUnknownOutcome(m));
}

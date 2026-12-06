using System;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Models;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one catch ladder for every Maxio call: turns SDK failures into <see cref="BillingException"/>
/// (a provider refusal with the caller-facing status and Maxio's reason) or
/// <see cref="UnknownOutcomeException"/> (Maxio may have acted).
/// </summary>
public class MaxioCaller
{
    /// <summary>Total budget for one request of this app, remedies included.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(90);

    private readonly ILogger<MaxioCaller> _logger;

    public MaxioCaller(ILogger<MaxioCaller> logger) => _logger = logger;

    public static CancellationTokenSource StartBudget(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        return cts;
    }

    public static string Reason(ApiError error, ErrorListResponse1? list)
    {
        if (list is { Errors.Count: > 0 }) return Trim(string.Join("; ", list.Errors));
        if (error.TryGetRawError(out var raw)) return Trim(raw.ReadAsString());
        return "Maxio refused the request.";
    }

    public static string Reason(RawError raw) => Trim(raw.ReadAsString());

    private static string Trim(string? s)
    {
        s = string.IsNullOrWhiteSpace(s) ? "Maxio refused the request." : s.Trim();
        return s.Length > 500 ? s[..500] : s;
    }

    /// <summary>Caller-facing status for a Maxio 4xx. 401/403/429 are our credentials/quota, not the caller's fault.</summary>
    private static int CallerStatus(int maxio) => maxio switch
    {
        401 or 403 => 502,
        429 => 503,
        _ => maxio
    };

    public Task<T> Call<T>(string op, Func<Task<T>> call) =>
        Run<T, RawError>(op, call, Reason);

    public async Task<T> Run<T, TErr>(string op, Func<Task<T>> call, Func<TErr, string> describe)
        where TErr : class
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (ApiException<TErr> ex)
        {
            throw Refusal(op, (int)ex.StatusCode, describe(ex.Error), ex);
        }
        catch (ResponseDeserializationException ex)
        {
            // 2xx: the call may have succeeded and its result is unreadable. Otherwise only the detail was lost.
            if ((int)ex.StatusCode is >= 200 and < 300)
                throw new UnknownOutcomeException($"Maxio answered {op} with a response that could not be read.", ex);
            throw Refusal(op, (int)ex.StatusCode, "Maxio refused the request.", ex);
        }
        catch (ApiException ex)
        {
            // An ApiException<OtherType> or any other status the typed catch did not take.
            throw Refusal(op, (int)ex.StatusCode, "Maxio refused the request.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio {Op} timed out", op);
            throw new UnknownOutcomeException($"Maxio did not answer {op} in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio {Op} connection failed", op);
            throw new UnknownOutcomeException($"Maxio could not be reached for {op}.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or unusable for {Op}", op);
            throw new BillingException(502, "Billing provider is unavailable.", null, ex);
        }
    }

    private BillingException Refusal(string op, int maxioStatus, string reason, Exception inner)
    {
        if (maxioStatus >= 500)
        {
            _logger.LogError("Maxio {Op} answered {Status}: {Reason}", op, maxioStatus, reason);
            return new UnknownOutcomeException($"Maxio answered {op} with {maxioStatus}.", inner);
        }
        _logger.LogInformation("Maxio {Op} refused with {Status}: {Reason}", op, maxioStatus, reason);
        var status = CallerStatus(maxioStatus);
        var message = status == 502 || status == 503 ? "Billing provider is unavailable." : reason;
        return new BillingException(status, message, maxioStatus, inner);
    }
}

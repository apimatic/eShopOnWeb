using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>One catch ladder translating SDK failures into BillingException (status + reason).</summary>
public static class MaxioErrors
{
    public static Task<T> Run<T>(ILogger logger, string op, Func<Task<T>> call) =>
        Run<T, ApiError>(logger, op, call, null);

    public static async Task<T> Run<T, TError>(ILogger logger, string op, Func<Task<T>> call,
        Func<TError, string?>? typedReason) where TError : ApiError
    {
        try
        {
            return await call();
        }
        catch (ApiException<TError> ex) when (typedReason != null)
        {
            string? reason = typedReason(ex.Error);
            if (reason == null && ex.Error.TryGetRawError(out var raw)) reason = Trim(raw.ReadAsString());
            throw Map(logger, op, ex.StatusCode, reason, ex);
        }
        catch (ApiException<RawError> ex)
        {
            throw Map(logger, op, ex.StatusCode, Trim(ex.Error.ReadAsString()), ex);
        }
        catch (ResponseDeserializationException ex)
        {
            logger.LogError(ex, "Maxio {Op}: unreadable response (status {Status})", op, (int)ex.StatusCode);
            throw new BillingException(502, "The billing system returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            throw Map(logger, op, ex.StatusCode, null, ex);
        }
        catch (SdkTimeoutException ex)
        {
            logger.LogError(ex, "Maxio {Op}: timeout", op);
            throw new BillingException(504, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            logger.LogError(ex, "Maxio {Op}: connection failure", op);
            throw new BillingException(502, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            logger.LogError(ex, "Maxio {Op}: credentials missing", op);
            throw new BillingException(502, "The billing system credentials are not configured.", ex);
        }
    }


    private static string? Trim(string? s) => string.IsNullOrWhiteSpace(s) ? null : (s.Length > 500 ? s[..500] : s);

    private static BillingException Map(ILogger logger, string op, HttpStatusCode status, string? reason, Exception ex)
    {
        int code = (int)status;
        string text = reason ?? $"billing system answered HTTP {code}";
        if (code is 401 or 403)
        {
            logger.LogError("Maxio {Op}: credentials rejected (HTTP {Status})", op, code);
            return new BillingException(502, "The billing system rejected the application's credentials.", ex);
        }
        if (code == 429)
        {
            logger.LogWarning("Maxio {Op}: rate limited", op);
            return new BillingException(503, "The billing system is busy, try again shortly.", ex);
        }
        if (code == 404)
        {
            logger.LogWarning("Maxio {Op}: HTTP 404 {Reason}", op, text);
            return new BillingException(404, text, ex);
        }
        if (code is >= 400 and < 500)
        {
            logger.LogWarning("Maxio {Op}: HTTP {Status} {Reason}", op, code, text);
            return new BillingException(code == 422 ? 422 : 409, text, ex);
        }
        logger.LogError(ex, "Maxio {Op}: HTTP {Status}", op, code);
        return new BillingException(502, "The billing system failed to process the request.", ex);
    }
}

public static class MaxioReason
{
    public static string? From(ErrorListResponse1? l) =>
        l == null ? null : string.Join("; ", l.Errors);
}

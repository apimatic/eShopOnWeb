using System;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The single place SDK failures become <see cref="BillingException"/>s: same ladder for every call.
/// Also owns the per-request time budget that spans every SDK call of one endpoint.
/// </summary>
public class MaxioCaller
{
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(90);

    private readonly ILogger<MaxioCaller> _logger;

    public MaxioCaller(ILogger<MaxioCaller> logger)
    {
        _logger = logger;
    }

    /// <summary>A read, or a write on an operation whose failure has no unknown outcome.</summary>
    public Task<T> Raw<T>(Func<Task<T>> call, string what) where T : class =>
        Run(call, what, null, (ApiException<RawError> e) => Detail(e.Error));

    /// <summary>
    /// A call whose typed 422 body is read by <paramref name="detail"/>. When <paramref name="settle"/> is given the
    /// call is a write: a lost connection is settled by re-reading (settle returns null when the write did not land).
    /// </summary>
    public Task<T> Typed<T, TError>(Func<Task<T>> call, string what, Func<TError, string?> detail,
        Func<Task<T?>>? settle = null) where TError : ApiError where T : class =>
        Run(call, what, settle, (ApiException<TError> e) => detail(e.Error) ?? (e.Error.TryGetRawError(out var raw) ? Detail(raw) : null));

    /// <summary>Case B write: lost connection is settled by re-reading.</summary>
    public Task<T> RawWrite<T>(Func<Task<T>> call, string what, Func<Task<T?>> settle) where T : class =>
        Run(call, what, settle, (ApiException<RawError> e) => Detail(e.Error));

    private static string? Detail(RawError raw)
    {
        try
        {
            var text = raw.ReadAsString();
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }
            text = text.Trim();
            return text.Length > 300 ? text[..300] : text;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task<T> Run<T, TApi>(Func<Task<T>> call, string what, Func<Task<T?>>? settle, Func<TApi, string?> detail)
        where TApi : ApiException where T : class
    {
        try
        {
            return await call();
        }
        catch (TApi ex)
        {
            throw Translate(what, (int)ex.StatusCode, detail(ex), ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio {What}: unreadable response (status {Status})", what, (int)ex.StatusCode);
            throw new BillingException(502, $"The billing system returned a response that could not be processed ({what}).", ex);
        }
        catch (ApiException ex)
        {
            throw Translate(what, (int)ex.StatusCode, null, ex);
        }
        catch (SdkConnectionException ex) // includes SdkTimeoutException
        {
            _logger.LogError(ex, "Maxio {What}: no usable answer", what);
            if (settle is null)
            {
                throw new BillingException(502, $"The billing system did not answer ({what}). Try again.", ex);
            }

            T? settled = null;
            try
            {
                settled = await settle();
            }
            catch (Exception settleEx) when (settleEx is SdkException or BillingException)
            {
                _logger.LogError(settleEx, "Maxio {What}: could not settle the outcome", what);
                throw new BillingException(502, $"The billing system did not answer and the outcome of '{what}' is unknown. Check the subscription before retrying.", ex);
            }

            if (settled is not null)
            {
                _logger.LogWarning("Maxio {What}: connection failed but the write had landed; settled by re-reading", what);
                return settled;
            }

            throw new BillingException(502, $"The billing system did not answer; '{what}' did not take effect. Try again.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or were refused");
            throw new BillingException(500, "Billing is misconfigured.", ex);
        }
    }

    private BillingException Translate(string what, int status, string? detail, Exception ex)
    {
        var reason = string.IsNullOrWhiteSpace(detail) ? "no further detail" : detail;
        switch (status)
        {
            case 401:
            case 403:
                _logger.LogError(ex, "Maxio {What}: credentials refused ({Status})", what, status);
                return new BillingException(500, "Billing is misconfigured.", ex);
            case 404:
                _logger.LogWarning("Maxio {What}: not found", what);
                return new BillingException(404, $"Not found in the billing system ({what}).", ex);
            case 429:
                _logger.LogWarning("Maxio {What}: rate limited", what);
                return new BillingException(503, "The billing system is busy. Try again shortly.", ex);
            case 422:
            case 400:
            case 409:
                _logger.LogWarning("Maxio {What}: refused ({Status})", what, status);
                return new BillingException(422, $"The billing system refused the request ({what}): {reason}", ex);
            default:
                _logger.LogError(ex, "Maxio {What}: status {Status}", what, status);
                return new BillingException(502, $"The billing system failed ({what}, status {status}).", ex);
        }
    }
}

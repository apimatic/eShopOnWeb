using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

/// <summary>
/// The one place SDK failures become <see cref="PayPalGatewayException"/>s: one ladder for every call.
/// Request bodies (card data) are never logged; only operation, status and PayPal's debug id are.
/// </summary>
public class PayPalCaller
{
    private readonly ILogger<PayPalCaller> _logger;

    public PayPalCaller(ILogger<PayPalCaller> logger) => _logger = logger;

    public static string? Describe(Error? e)
    {
        if (e is null) return null;
        var issues = e.Details is { Count: > 0 } d
            ? " (" + string.Join("; ", d.Select(x => x.Issue + (string.IsNullOrEmpty(x.Description) ? "" : ": " + x.Description))) + ")"
            : "";
        return $"{e.Name}: {e.Message}{issues}";
    }

    public static string? Describe(ErrorPaymentMethodTokens? e)
    {
        if (e is null) return null;
        var issues = e.Details is { Count: > 0 } d
            ? string.Join("; ", d.Select(x => x.Description))
            : null;
        return issues;
    }

    public static string? Describe(CreateOrderError e) => e.TryGetError(out var x) ? Describe(x) : null;
    public static string? Describe(AuthorizeOrderError e) => e.TryGetError(out var x) ? Describe(x) : null;
    public static string? Describe(CaptureAuthorizedPaymentError e) => e.TryGetError(out var x) ? Describe(x) : null;
    public static string? Describe(ReauthorizePaymentError e) => e.TryGetError(out var x) ? Describe(x) : null;
    public static string? Describe(RefundCapturedPaymentError e) => e.TryGetError(out var x) ? Describe(x) : null;
    public static string? Describe(CreateSetupTokenError e) => e.TryGetErrorPaymentMethodTokens(out var x) ? Describe(x) : null;
    public static string? Describe(CreatePaymentTokenError e) => e.TryGetErrorPaymentMethodTokens(out var x) ? Describe(x) : null;

    public Task<T> Run<T>(string operation, Func<Task<T>> call) => Run<T, object>(operation, call, null);

    public async Task<T> Run<T, TError>(string operation, Func<Task<T>> call, Func<TError, string?>? detail)
        where TError : class
    {
        try
        {
            return await call();
        }
        catch (ApiException<TError> ex)
        {
            string? text = null;
            try { text = detail?.Invoke(ex.Error); } catch { /* best effort */ }
            throw Translate(operation, ex, text);
        }
        catch (ResponseDeserializationException ex)
        {
            // 2xx: the call may have succeeded and we cannot read the result -> unknown outcome.
            var unknown = (int)ex.StatusCode is >= 200 and < 300;
            throw Translate(operation, ex, null, unknown);
        }
        catch (ApiException ex)
        {
            throw Translate(operation, ex, null);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning("PayPal {Operation} timed out", operation);
            throw new PayPalGatewayException("PayPal did not answer in time; the outcome is unknown.", HttpStatusCode.GatewayTimeout, unknown: true, inner: ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning("PayPal {Operation} connection failed", operation);
            throw new PayPalGatewayException("PayPal could not be reached; the outcome is unknown.", HttpStatusCode.BadGateway, unknown: true, inner: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError("PayPal {Operation}: credentials missing or rejected", operation);
            throw new PayPalGatewayException("The payment provider is unavailable (merchant credentials rejected).", HttpStatusCode.BadGateway, inner: ex);
        }
    }

    private PayPalGatewayException Translate(string operation, ApiException ex, string? detail, bool unknown = false)
    {
        string? debugId = null;
        if (ex.Headers.TryGetValues("PayPal-Debug-Id", out var vals)) debugId = vals.FirstOrDefault();
        var code = (int)ex.StatusCode;
        _logger.LogWarning("PayPal {Operation} failed: HTTP {Status}, debug_id {DebugId}, {Detail}", operation, code, debugId, detail);

        HttpStatusCode mapped = code switch
        {
            401 or 403 => HttpStatusCode.BadGateway,        // our credentials/permissions
            429 => HttpStatusCode.ServiceUnavailable,        // our quota
            404 => HttpStatusCode.NotFound,
            409 => HttpStatusCode.Conflict,
            400 or 422 => HttpStatusCode.UnprocessableEntity,
            >= 400 and < 500 => HttpStatusCode.UnprocessableEntity,
            _ => HttpStatusCode.BadGateway
        };
        var message = mapped == HttpStatusCode.BadGateway && !unknown
            ? "The payment provider is unavailable."
            : unknown ? "PayPal returned a response that could not be processed; the outcome is unknown."
            : "PayPal refused the request.";
        if (!string.IsNullOrEmpty(detail) && (code is 400 or 404 or 409 or 422)) message += " " + detail;
        return new PayPalGatewayException(message, mapped, unknown, debugId, ex);
    }
}

using System;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The single place where a failure of the studio integration becomes an HTTP answer. The app's own refusals and
/// the provider's refusals that the caller can act on become 4xx with a reason; credentials, quota, transport and
/// unreadable answers are our side of the fence (5xx) and never leak SDK or provider internals.
/// </summary>
public static class StudioResults
{
    public static async Task<IResult> Run(Func<Task<IResult>> action, ILogger logger, HttpContext http)
    {
        try
        {
            return await action();
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
        {
            return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
        }
        catch (Exception ex)
        {
            var (status, code, message) = Map(ex);
            if (status >= 500)
            {
                logger.LogError(ex, "Studio request failed: {Code}", code);
            }
            else
            {
                logger.LogInformation("Studio request refused: {Status} {Code}", status, code);
            }

            return Results.Json(new StudioError(status, code, message), statusCode: status);
        }
    }

    public static (int Status, string Code, string Message) Map(Exception ex)
    {
        switch (ex)
        {
            case StudioException s:
                return (s.Status, s.Code, s.Message);

            case ResponseDeserializationException d:
                // 2xx: the outcome is unknown. Otherwise the provider refused and only the detail was lost.
                return FromStatus((int)d.StatusCode, "studio_unreadable_answer", "The studio system's answer could not be processed.");

            case ApiException api:
                return FromStatus((int)api.StatusCode, ProviderCode(api), ProviderMessage(api));

            case SdkTimeoutException:
                return (504, "studio_timeout", "The studio system did not answer in time.");

            case SdkConnectionException:
                return (502, "studio_unreachable", "The studio system could not be reached.");

            case AuthSchemeException:
                return (502, "studio_unavailable", "The studio system is not available.");

            case OperationCanceledException:
                return (504, "studio_timeout", "The studio system did not answer in time.");

            default:
                return (500, "unexpected_error", "Unexpected error.");
        }
    }

    private static (int, string, string) FromStatus(int status, string fallbackCode, string fallbackMessage)
    {
        return status switch
        {
            // OUR credentials or OUR quota: the caller did nothing wrong and cannot fix it.
            401 or 403 => (502, "studio_unavailable", "The studio system is not available."),
            429 => (503, "studio_busy", "The studio system is busy; try again shortly."),
            400 or 404 or 409 or 422 => (status, fallbackCode, fallbackMessage),
            _ => (502, "studio_unavailable", "The studio system is not available."),
        };
    }

    private static ApiErrorModel? ErrorOf(ApiException ex)
    {
        try
        {
            if (ex is ApiException<RawError> raw)
            {
                return raw.Error.ReadAsJson<ApiErrorResponseModel>()?.Error;
            }
        }
        catch (Exception)
        {
            // a body that is not Mindbody's error shape: no detail
        }

        return null;
    }

    private static string ProviderCode(ApiException ex) =>
        ErrorOf(ex)?.Code is { Length: > 0 } c ? "studio_" + c.ToLowerInvariant() : "studio_refused";

    private static string ProviderMessage(ApiException ex) =>
        ErrorOf(ex)?.Message is { Length: > 0 } m ? m : "The studio system refused the request.";
}

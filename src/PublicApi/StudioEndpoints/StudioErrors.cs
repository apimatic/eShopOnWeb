using System;
using System.Net;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The one place SDK failures become caller-facing statuses.</summary>
public static class StudioErrors
{
    /// <summary>True when the connection failed or the call was cut off: the write may still have landed.</summary>
    public static bool IsUnknownOutcome(Exception ex) =>
        ex is SdkConnectionException or OperationCanceledException
        // a 2xx whose body the SDK cannot read: the studio acted, the app just cannot see what it answered
        || (ex is ResponseDeserializationException r && (int)r.StatusCode is >= 200 and < 300);

    public static bool IsAuthRejection(Exception ex) =>
        ex is ApiException api && (api.StatusCode == HttpStatusCode.Unauthorized || api.StatusCode == HttpStatusCode.Forbidden);

    public static bool IsClientRefusal(Exception ex) =>
        ex is ApiException api && (int)api.StatusCode is >= 400 and < 500
        && api.StatusCode != HttpStatusCode.Unauthorized && api.StatusCode != HttpStatusCode.Forbidden
        && api.StatusCode != HttpStatusCode.TooManyRequests && api.StatusCode != HttpStatusCode.RequestTimeout;

    public static StudioException Translate(Exception ex)
    {
        switch (ex)
        {
            case StudioException s:
                return s;
            case SdkTimeoutException:
                return new StudioException(504, "The studio system did not answer in time.", ex);
            case SdkConnectionException:
                return new StudioException(502, "The studio system could not be reached.", ex);
            case AuthSchemeException:
                return new StudioException(503, "The studio integration is not authorised.", ex);
            case ApiException api:
                var status = (int)api.StatusCode;
                if (api.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    return new StudioException(502, "The studio system rejected the app's credentials.", ex);
                if (api.StatusCode == HttpStatusCode.TooManyRequests)
                    return new StudioException(503, "The studio system is busy; try again shortly.", ex);
                if (status is >= 400 and < 500)
                    return new StudioException(422, "The studio system refused the request: " + Reason(api), ex);
                return new StudioException(502, "The studio system failed to process the request.", ex);
            default:
                return new StudioException(502, "The studio system failed to process the request.", ex);
        }
    }

    /// <summary>Mindbody's own code and message from an error body, when there is one.</summary>
    public static string Reason(ApiException api)
    {
        try
        {
            if (api is ApiException<RawError> raw)
            {
                var model = raw.Error.ReadAsJson<ApiErrorResponseModel>();
                var err = model?.Error;
                if (err != null && !string.IsNullOrWhiteSpace(err.Message))
                    return string.IsNullOrWhiteSpace(err.Code) ? err.Message! : $"{err.Code}: {err.Message}";
            }
        }
        catch (Exception)
        {
            // an unreadable error body only loses the detail; the status stays
        }
        return $"HTTP {(int)api.StatusCode}";
    }
}

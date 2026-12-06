using System;
using System.Net;
using System.Text.Json;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The app cannot carry out a request: surfaces as a 4xx (or 502 for an upstream failure) with a reason.
/// </summary>
public class BillingException : Exception
{
    public HttpStatusCode StatusCode { get; }

    public BillingException(HttpStatusCode statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }

    public static BillingException NotFound(string message) => new(HttpStatusCode.NotFound, message);
    public static BillingException BadRequest(string message) => new(HttpStatusCode.BadRequest, message);
    public static BillingException Conflict(string message) => new(HttpStatusCode.Conflict, message);

    /// <summary>Translates a failed Maxio call into the app's answer, keeping Maxio's reason.</summary>
    public static BillingException FromMaxio(Exception ex, string action)
    {
        switch (ex)
        {
            case ApiException api:
                var reason = ReadReason(api);
                var status = (int)api.StatusCode;
                if (status == 404) return new(HttpStatusCode.NotFound, $"{action}: not found. {reason}".Trim(), ex);
                if (status == 409) return new(HttpStatusCode.Conflict, $"{action}: {reason}", ex);
                if (status is 400 or 422) return new((HttpStatusCode)422, $"{action}: {reason}", ex);
                if (status == 429) return new(HttpStatusCode.ServiceUnavailable, $"{action}: billing system is busy, try later.", ex);
                return new(HttpStatusCode.BadGateway, $"{action}: billing system answered {status}. {reason}".Trim(), ex);
            case SdkTimeoutException:
            case SdkConnectionException:
                return new(HttpStatusCode.BadGateway, $"{action}: billing system is unreachable; the outcome is unknown, check the subscription before retrying.", ex);
            default:
                return new(HttpStatusCode.BadGateway, $"{action}: billing system call failed ({ex.GetType().Name}).", ex);
        }
    }

    private static string ReadReason(ApiException api)
    {
        var error = api.GetType().GetProperty("Error")?.GetValue(api);
        try
        {
            if (error is RawError raw) return Trim(raw.ReadAsString());
            if (error is ApiError)
            {
                foreach (var m in error.GetType().GetMethods())
                {
                    if (!m.Name.StartsWith("TryGet") || m.Name == "TryGetRawError" || m.GetParameters().Length != 1) continue;
                    var args = new object?[] { null };
                    if (m.Invoke(error, args) is true && args[0] != null)
                        return Trim(args[0] is RawError r ? r.ReadAsString() : JsonSerializer.Serialize(args[0], args[0]!.GetType()));
                }
                if (error is ApiError e && e.TryGetRawError(out var fallback)) return Trim(fallback.ReadAsString());
            }
        }
        catch (Exception)
        {
            // fall through to the generic reason
        }
        return string.Empty;
    }

    private static string Trim(string s) => s.Length > 500 ? s[..500] : s;
}

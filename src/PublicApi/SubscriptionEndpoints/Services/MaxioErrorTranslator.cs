using System;
using System.Net;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Services;

/// <summary>
/// Converts SDK failures into one caller-safe error type. Provider 4xx (except our own auth and
/// quota failures) keeps its status; transport, timeout, deserialization and our credential
/// faults become 5xx so the caller is not told it did something wrong when it did not.
/// </summary>
public static class MaxioErrorTranslator
{
    public static MaxioBillingException FromApiStatus(
        HttpStatusCode status, string operation, string? detail, Exception inner)
    {
        var code = (int)status;
        var mapped = status switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => 502, // our credentials
            HttpStatusCode.TooManyRequests => 503,                          // our quota
            _ when code is >= 400 and < 500 => code,                         // caller's request
            _ => 502                                                         // provider/unknown
        };

        var safeDetail = Truncate(detail, 300) ?? "The provider rejected the request.";
        return new MaxioBillingException(mapped, $"Maxio {operation}: {safeDetail}", inner);
    }

    public static MaxioBillingException FromDeserialization(
        ResponseDeserializationException ex, string operation)
    {
        // A malformed 2xx leaves the write outcome unknown; a malformed error body means the
        // request was rejected but only its detail was lost — keep that status.
        var code = (int)ex.StatusCode;
        if (code is >= 200 and < 300)
        {
            return new MaxioBillingException(
                502, $"Maxio {operation}: unreadable provider response.", ex, outcomeUnknown: true);
        }

        var mapped = code is >= 400 and < 500 ? code : 502;
        return new MaxioBillingException(mapped, $"Maxio {operation}: unreadable provider error.", ex);
    }

    public static MaxioBillingException FromTimeout(SdkTimeoutException ex, string operation) =>
        new(504, $"Maxio {operation} timed out.", ex, outcomeUnknown: true);

    public static MaxioBillingException FromConnection(SdkConnectionException ex, string operation) =>
        new(502, $"Maxio {operation} could not be reached.", ex, outcomeUnknown: true);

    public static MaxioBillingException FromAuthentication(AuthSchemeException ex, string operation) =>
        new(502, $"Maxio {operation} credentials are unavailable on this host.", ex);

    public static MaxioBillingException FromConflict(string message) =>
        new(409, message);

    public static MaxioBillingException FromNotFound(string message) =>
        new(404, message);

    private static string? Truncate(string? value, int max) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Length <= max ? value : value[..max];
}

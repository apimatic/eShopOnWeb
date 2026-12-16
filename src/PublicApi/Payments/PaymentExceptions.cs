using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class PaymentOperationException : Exception
{
    public PaymentOperationException(HttpStatusCode statusCode, string message, string? code = null)
        : base(message)
    {
        StatusCode = (int)statusCode;
        Code = code;
    }

    public int StatusCode { get; }
    public string? Code { get; }
}

public class PayPalApiException : PaymentOperationException
{
    public PayPalApiException(int payPalStatusCode, string errorName, string message, IReadOnlyList<string> issues, string? debugId)
        : base(MapStatus(payPalStatusCode), BuildMessage(errorName, message, issues, debugId), errorName)
    {
        PayPalStatusCode = payPalStatusCode;
        ErrorName = errorName;
        Issues = issues;
        DebugId = debugId;
    }

    public int PayPalStatusCode { get; }
    public string ErrorName { get; }
    public IReadOnlyList<string> Issues { get; }
    public string? DebugId { get; }

    private static HttpStatusCode MapStatus(int payPalStatusCode)
    {
        if (payPalStatusCode == 401 || payPalStatusCode == 403)
        {
            return HttpStatusCode.BadGateway;
        }

        if (payPalStatusCode >= 500)
        {
            return HttpStatusCode.BadGateway;
        }

        if (payPalStatusCode == 404)
        {
            return HttpStatusCode.NotFound;
        }

        if (payPalStatusCode == 409)
        {
            return HttpStatusCode.Conflict;
        }

        return HttpStatusCode.UnprocessableEntity;
    }

    private static string BuildMessage(string errorName, string message, IReadOnlyList<string> issues, string? debugId)
    {
        var details = issues.Count > 0 ? $" ({string.Join("; ", issues)})" : string.Empty;
        var debug = string.IsNullOrWhiteSpace(debugId) ? string.Empty : $" [debugId: {debugId}]";
        var name = string.IsNullOrWhiteSpace(errorName) ? "PAYPAL_ERROR" : errorName;
        return $"PayPal request failed: {name}: {message}{details}{debug}";
    }
}

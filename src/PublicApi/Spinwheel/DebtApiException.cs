using System;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>
/// An error the API answers with a specific status code and a reason.
/// </summary>
public class DebtApiException : Exception
{
    public int StatusCode { get; }

    public DebtApiException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }
}

/// <summary>
/// Spinwheel answered with a non-success status.
/// </summary>
public class SpinwheelException : Exception
{
    public int StatusCode { get; }

    public SpinwheelException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }

    /// <summary>
    /// The status the eShopOnWeb API answers with when Spinwheel rejects a call.
    /// </summary>
    public DebtApiException ToApiException(string context)
    {
        var status = StatusCode switch
        {
            400 or 404 or 409 or 422 => StatusCode,
            429 => 503,
            _ => 502
        };
        var reason = status == 502 && StatusCode is 401 or 403
            ? $"{context}: Spinwheel refused this application's credentials or access."
            : $"{context}: {Message}";
        return new DebtApiException(status, reason);
    }
}

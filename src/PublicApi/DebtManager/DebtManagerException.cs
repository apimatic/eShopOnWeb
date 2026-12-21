using System;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.DebtManager;

/// <summary>
/// A debt-manager request the app cannot carry out. Always a 4xx status with a caller-safe reason.
/// </summary>
public sealed class DebtManagerException : Exception
{
    public DebtManagerException(int statusCode, string reason, Exception? innerException = null)
        : base(reason, innerException)
    {
        if (statusCode < 400 || statusCode > 499)
        {
            throw new ArgumentOutOfRangeException(nameof(statusCode), "Debt manager failures are always 4xx.");
        }
        StatusCode = statusCode;
    }

    public int StatusCode { get; }

    public string Reason => Message;

    public static DebtManagerException NotLinked() => new(StatusCodes.Status409Conflict,
        "No Spinwheel user is linked to this shopper. Link one with PUT /api/debts/link first.");

    /// <summary>The single mapping from a Spinwheel failure to what the shopper's app is told.</summary>
    public static DebtManagerException From(SpinwheelFailure failure) => failure.Kind switch
    {
        SpinwheelFailureKind.Rejected => new(StatusCodes.Status422UnprocessableEntity,
            $"Spinwheel rejected the request: {failure.Reason}", failure),
        SpinwheelFailureKind.NotFound => new(StatusCodes.Status404NotFound,
            $"Spinwheel does not know it: {failure.Reason}", failure),
        SpinwheelFailureKind.Conflict => new(StatusCodes.Status409Conflict,
            $"Spinwheel refused the request: {failure.Reason}", failure),
        SpinwheelFailureKind.RateLimited => new(StatusCodes.Status429TooManyRequests,
            "Spinwheel is receiving too many requests right now. Try again shortly.", failure),
        SpinwheelFailureKind.Credentials => new(StatusCodes.Status424FailedDependency,
            "Spinwheel refused the debt manager's access for this request. This is not something the shopper can fix; "
            + "contact support if it persists.", failure),
        SpinwheelFailureKind.UnknownOutcome => new(StatusCodes.Status424FailedDependency,
            "Spinwheel did not confirm the change in time. Sending the same request again is safe.", failure),
        // Our own credentials, Spinwheel outages and unreadable answers: the shopper did nothing wrong.
        _ => new(StatusCodes.Status424FailedDependency,
            "Spinwheel is unavailable right now. Try again shortly.", failure),
    };
}

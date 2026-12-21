using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Services;

/// <summary>
/// The single failure type the subscription endpoints surface. Messages are caller-safe;
/// provider bodies and SDK exception text never reach the wire.
/// </summary>
public sealed class SubscriptionException : Exception
{
    public int StatusCode { get; }

    public SubscriptionException(string message, HttpStatusCode statusCode, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = (int)statusCode;
    }

    public static SubscriptionException InvalidPlan(string planHandle) =>
        new($"The plan '{planHandle}' is not available in the configured subscription catalog.", HttpStatusCode.BadRequest);

    public static SubscriptionException InProgress(string what) =>
        new($"A {what} for this shopper is already in progress. Retry shortly.", HttpStatusCode.Conflict);

    public static SubscriptionException ProviderUnavailable(string what, Exception? inner = null) =>
        new($"The billing provider could not {what}. The outcome is being reconciled; retry shortly.", HttpStatusCode.BadGateway, inner);

    public static SubscriptionException ProviderRejected(HttpStatusCode status) =>
        new($"The billing provider rejected the request (HTTP {(int)status}).", status >= HttpStatusCode.BadRequest && status < HttpStatusCode.InternalServerError
            ? status
            : HttpStatusCode.BadGateway);
}

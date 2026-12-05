using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The application cannot carry out the request: a 4xx status and a reason for the caller.</summary>
public class StudioException : Exception
{
    public StudioException(HttpStatusCode status, string reason, Exception? inner = null) : base(reason, inner)
    {
        Status = status;
    }

    public HttpStatusCode Status { get; }
    public string Reason => Message;

    public static StudioException BadRequest(string reason) => new(HttpStatusCode.BadRequest, reason);
    public static StudioException NotFound(string reason) => new(HttpStatusCode.NotFound, reason);
    public static StudioException Conflict(string reason) => new(HttpStatusCode.Conflict, reason);
    public static StudioException Unprocessable(string reason) => new(HttpStatusCode.UnprocessableEntity, reason);
}

/// <summary>
/// A call to Mindbody did not produce a usable success. Translated to a 4xx with a caller-safe reason; the
/// provider's own text is only passed on when the studio refused the request itself.
/// </summary>
public class StudioProviderException : StudioException
{
    public StudioProviderException(HttpStatusCode? providerStatus, string? code, string? providerMessage, bool outcomeUnknown, Exception? inner = null)
        : base(Map(providerStatus, outcomeUnknown), Reason(providerStatus, providerMessage, outcomeUnknown), inner)
    {
        ProviderStatus = providerStatus;
        Code = code;
        OutcomeUnknown = outcomeUnknown;
    }

    public HttpStatusCode? ProviderStatus { get; }
    public string? Code { get; }

    /// <summary>True when a write may have been carried out although no usable answer came back.</summary>
    public bool OutcomeUnknown { get; }

    private static bool Refusal(HttpStatusCode? s, bool unknown) =>
        s is { } v && (int)v >= 400 && (int)v < 500
        && v != HttpStatusCode.Unauthorized && v != HttpStatusCode.Forbidden && v != HttpStatusCode.TooManyRequests
        && !unknown;

    private static HttpStatusCode Map(HttpStatusCode? s, bool unknown)
    {
        if (!Refusal(s, unknown))
            return HttpStatusCode.FailedDependency;
        return s == HttpStatusCode.NotFound ? HttpStatusCode.NotFound
            : s == HttpStatusCode.Conflict ? HttpStatusCode.Conflict
            : HttpStatusCode.UnprocessableEntity;
    }

    private static string Reason(HttpStatusCode? s, string? message, bool unknown)
    {
        if (Refusal(s, unknown))
            return string.IsNullOrWhiteSpace(message) ? "The studio refused the request." : $"The studio refused the request: {message}";
        return unknown
            ? "The studio did not answer in time and the outcome could not be confirmed yet; please retry."
            : "The studio system is temporarily unavailable; please retry.";
    }
}

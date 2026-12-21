using System;
using System.Linq;
using System.Net;
using SpinwheelApi.Core.ErrorResponse;
using SpinwheelApi.Core.Exceptions;
using SpinwheelApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>
/// Translates Spinwheel SDK failures into caller-facing <see cref="SpinwheelException"/>s.
/// <para>
/// The typed-error <c>Desc(...)</c> overloads read the server's own reason off each standard error
/// body; a call site that catches a concrete <c>ApiException&lt;{Operation}Error&gt;</c> dispatches
/// <c>ex.Error.Match(...)</c> through these by name and hands the result to <see cref="MapProvider"/>.
/// <see cref="Translate"/> covers the rest of the SdkException family (connection, timeout, decode,
/// auth), none of which carry a typed body.
/// </para>
/// </summary>
internal static class SpinwheelErrorTranslator
{
    // --- Server-reason readers, one per standard error body (all expose Status.Desc). ---
    public static string Desc(BadRequestResponse r) => r.Status.Desc;
    public static string Desc(NotFoundResponse r) => r.Status.Desc;
    public static string Desc(UnauthorizedResponse r) => r.Status.Desc;
    public static string Desc(InternalServerErrorResponse r) => r.Status.Desc;

    public static string Desc(LiabilitiesErrorResponse r) =>
        r.Status.Desc
        ?? r.Status.Messages?.FirstOrDefault()?.Desc
        ?? "Spinwheel rejected the request.";

    /// <summary>The fallback arm for an undeclared status: no typed body, just the raw status.</summary>
    public static string Raw(RawError r) => $"Spinwheel returned HTTP {(int)r.StatusCode}.";

    /// <summary>
    /// Map a Spinwheel HTTP error status + its server reason to a caller-facing exception.
    /// Caller-fixable statuses (400/404/409 and other 4xx) are surfaced with the server's reason;
    /// statuses that mean our own credentials/quota are at fault (401/403/429/5xx) become a 5xx with
    /// a generic, leak-free message.
    /// </summary>
    public static SpinwheelException MapProvider(HttpStatusCode providerStatus, string reason, Exception inner)
    {
        int s = (int)providerStatus;
        int endpointStatus = s switch
        {
            401 or 403 => 502, // our credentials / permissions — not the caller's fault
            429 => 503,        // our quota is spent
            >= 500 => 502,     // provider is down
            >= 400 and < 500 => s, // the caller's request was rejected — surface it (400/404/409/…)
            _ => 502,
        };

        string callerReason = s switch
        {
            401 or 403 => "The debt service is temporarily unavailable.",
            429 => "The debt service is busy. Please try again shortly.",
            >= 500 => "The debt service is temporarily unavailable.",
            _ => reason,
        };

        return new SpinwheelException(endpointStatus, callerReason, inner);
    }

    /// <summary>
    /// Translate the non-typed members of the SdkException family (connection, timeout, decode, auth)
    /// into a caller-facing exception. A typed <c>ApiException&lt;TError&gt;</c> is handled at the call
    /// site instead (it needs the concrete error type to read the body).
    /// </summary>
    public static SpinwheelException Translate(SdkException ex) => ex switch
    {
        SdkTimeoutException =>
            new SpinwheelException(504, "The debt service did not respond in time.", ex),
        SdkConnectionException =>
            new SpinwheelException(502, "The debt service is unreachable.", ex),
        // A non-2xx body that did not match its declared error shape still means the request was
        // rejected; a 2xx that did not deserialize is a genuinely unknown outcome.
        ResponseDeserializationException d when (int)d.StatusCode >= 400 =>
            MapProvider(d.StatusCode, "The debt service returned an unreadable response.", ex),
        ResponseDeserializationException =>
            new SpinwheelException(502, "The debt service returned an unreadable response.", ex),
        AuthSchemeException =>
            new SpinwheelException(502, "The debt service is not configured correctly.", ex),
        ApiException a => MapProvider(a.StatusCode, $"Spinwheel returned HTTP {(int)a.StatusCode}.", ex),
        _ => new SpinwheelException(502, "The debt service is temporarily unavailable.", ex),
    };
}

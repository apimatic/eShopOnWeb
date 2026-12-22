using System;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The one ladder that turns Maxio SDK exceptions into <see cref="MaxioBillingException"/>.
/// Every service uses the same mapping, so a failure kind has the same outcome everywhere:
/// provider 401/403 (our credentials) and 5xx become 502; 429 becomes 503; other 4xx the
/// caller can act on pass through with a caller-safe message; transport failures become
/// 502; timeouts 504. Operation-specific typed error bodies are read and logged at the
/// call site (typed accessors cannot be factored into a shared helper); this class only
/// carries the generic arms.
/// </summary>
internal static class MaxioErrorTranslator
{
    public static MaxioBillingException FromApiException(ApiException exception, string callerSafeMessage)
    {
        return ((int)exception.StatusCode) switch
        {
            // Our credentials or our quota — the caller did nothing wrong and cannot fix it.
            401 or 403 => new MaxioBillingException(502, "The billing provider rejected our credentials.", exception),
            429 => new MaxioBillingException(503, "The billing provider is rate-limiting requests; try again shortly.", exception),

            // The provider rejected the caller's request — hand back the same status so they can act on it.
            >= 400 and < 500 => new MaxioBillingException((int)exception.StatusCode, callerSafeMessage, exception),

            // Provider 5xx — no meaningful caller status.
            _ => new MaxioBillingException(502, "The billing provider is unavailable.", exception),
        };
    }

    public static MaxioBillingException FromConnection(SdkConnectionException exception, string callerSafeMessage)
    {
        // SdkTimeoutException derives from SdkConnectionException and is caught before this
        // arm at the call sites; reaching here means the provider was unreachable.
        return new MaxioBillingException(502, callerSafeMessage, exception);
    }

    public static MaxioBillingException FromTimeout(SdkTimeoutException exception, string callerSafeMessage)
    {
        return new MaxioBillingException(504, callerSafeMessage, exception);
    }

    public static MaxioBillingException FromCredentials(AuthSchemeException exception)
    {
        return new MaxioBillingException(502, "Billing provider credentials are missing or invalid.", exception);
    }

    /// <summary>
    /// A write whose outcome could not be settled (the provider may already have acted):
    /// 503 "try again", never a bare failure. The duplicate claim is deliberately kept so
    /// the retry settles via the claim's reconciliation reference instead of writing twice.
    /// </summary>
    public static MaxioBillingException UnknownOutcome(string callerSafeMessage, Exception? innerException = null)
    {
        return new MaxioBillingException(503, callerSafeMessage, innerException);
    }
}
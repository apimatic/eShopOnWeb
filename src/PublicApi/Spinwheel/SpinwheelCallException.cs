using System;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>
/// A Spinwheel call that could not be carried out. Carries the provider's HTTP status (when it answered) and a
/// caller-safe reason; never an SDK type name, URL or request body.
/// </summary>
public sealed class SpinwheelCallException : Exception
{
    public SpinwheelCallException(string reason, int? providerStatus, string? providerCode, bool outcomeUnknown, Exception? innerException = null)
        : base(reason, innerException)
    {
        Reason = reason;
        ProviderStatus = providerStatus;
        ProviderCode = providerCode;
        OutcomeUnknown = outcomeUnknown;
    }

    /// <summary>Caller-safe explanation.</summary>
    public string Reason { get; }

    /// <summary>HTTP status Spinwheel answered with; null when it did not answer (transport failure, timeout).</summary>
    public int? ProviderStatus { get; }

    /// <summary>Spinwheel's <c>status.desc</c> code (e.g. <c>INCORRECT</c>), when it sent one.</summary>
    public string? ProviderCode { get; }

    /// <summary>True when the request may have reached Spinwheel and been acted on (no usable answer came back).</summary>
    public bool OutcomeUnknown { get; }

    /// <summary>True when Spinwheel answered with a refusal of the request itself (4xx other than auth and rate limits).</summary>
    public bool IsRejection => ProviderStatus is >= 400 and < 500 and not (401 or 403 or 429);

    /// <summary>
    /// The 4xx status this app answers with. Spinwheel's refusal of the caller's data keeps its status; a failure that is
    /// not the caller's (our credentials, Spinwheel down, no answer) is 424 Failed Dependency.
    /// </summary>
    public int ClientStatus => ProviderStatus switch
    {
        400 => 400,
        404 => 404,
        409 => 409,
        422 => 422,
        429 => 429,
        _ => 424,
    };
}

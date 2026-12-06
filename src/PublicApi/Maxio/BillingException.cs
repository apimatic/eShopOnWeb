using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// A billing request the app cannot carry out. <see cref="Status"/> is the 4xx/5xx answered to the caller and
/// <see cref="Exception.Message"/> the reason. Never carries SDK type names or URLs.
/// </summary>
public class BillingException : Exception
{
    public int Status { get; }
    /// <summary>The status Maxio answered, when it answered.</summary>
    public int? MaxioStatus { get; }
    /// <summary>True when the write may have reached Maxio (transport failure, 5xx, unreadable 2xx body).</summary>
    public bool OutcomeUnknown { get; }

    public BillingException(int status, string message, int? maxioStatus = null, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
        MaxioStatus = maxioStatus;
        OutcomeUnknown = outcomeUnknown;
    }
}

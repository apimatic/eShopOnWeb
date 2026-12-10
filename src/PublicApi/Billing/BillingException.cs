using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>An error the API answers with a 4xx/5xx status and a reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    /// <summary>True when the call may have reached Maxio before the connection failed.</summary>
    public bool OutcomeUnknown { get; }

    public BillingException(int statusCode, string reason, Exception? inner = null, bool outcomeUnknown = false)
        : base(reason, inner)
    {
        StatusCode = statusCode;
        OutcomeUnknown = outcomeUnknown;
    }
}

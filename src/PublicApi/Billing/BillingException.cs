using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>An answer the app gives when it cannot carry out a request: a status and a reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }
    /// <summary>The Maxio status that caused this, when it came from Maxio.</summary>
    public int? MaxioStatus { get; }

    public BillingException(int statusCode, string message, int? maxioStatus = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        MaxioStatus = maxioStatus;
    }
}

/// <summary>The connection failed (or Maxio answered 5xx) after Maxio may have acted.</summary>
public class UnknownOutcomeException : BillingException
{
    public UnknownOutcomeException(string message, Exception? inner = null) : base(502, message, null, inner) { }
}

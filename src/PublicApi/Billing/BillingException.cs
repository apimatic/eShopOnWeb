using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The app cannot carry out a request; the status and message go to the caller.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }
    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

/// <summary>Maxio answered with a 4xx/5xx refusal whose meaning is carried in <see cref="Reasons"/>.</summary>
public class MaxioRefusal : Exception
{
    public HttpStatusCode Status { get; }
    public string Reasons { get; }
    public MaxioRefusal(HttpStatusCode status, string reasons, Exception? inner = null)
        : base($"Maxio refused the request (HTTP {(int)status}): {reasons}", inner)
    {
        Status = status;
        Reasons = reasons;
    }
}

/// <summary>The connection failed (or a 2xx body was unreadable) after Maxio may already have acted.</summary>
public class MaxioUnknownOutcome : Exception
{
    public MaxioUnknownOutcome(string message, Exception? inner = null) : base(message, inner) { }
}

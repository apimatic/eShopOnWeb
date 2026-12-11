using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Caller-safe failure of a billing operation, carrying the HTTP status to present.</summary>
public class BillingException : Exception
{
    public BillingException(HttpStatusCode statusCode, string message, Exception? inner = null, bool nothingWritten = false) : base(message, inner)
    {
        StatusCode = statusCode;
        NothingWritten = nothingWritten;
    }

    public HttpStatusCode StatusCode { get; }

    /// <summary>True when Maxio definitively did not act, so a held claim may be released.</summary>
    public bool NothingWritten { get; }
}

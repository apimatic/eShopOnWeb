using System;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints.Spinwheel;

/// <summary>
/// Thrown when the debt manager cannot carry out a request. Carries the HTTP status the endpoint
/// should answer with and a caller-safe reason. Never carries a raw SDK or framework message.
/// </summary>
public class DebtManagerException : Exception
{
    public int StatusCode { get; }

    public DebtManagerException(int statusCode, string reason) : base(reason)
    {
        StatusCode = statusCode;
    }

    public DebtManagerException(int statusCode, string reason, Exception inner) : base(reason, inner)
    {
        StatusCode = statusCode;
    }
}

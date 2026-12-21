using System;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// The app cannot carry out a request; carries the 4xx status and the reason given to the caller.
/// </summary>
public class DebtException : Exception
{
    public int StatusCode { get; }

    public DebtException(int statusCode, string reason) : base(reason)
    {
        StatusCode = statusCode;
    }
}

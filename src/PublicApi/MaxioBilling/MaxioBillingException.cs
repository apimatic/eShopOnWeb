using System;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

/// <summary>
/// A billing request that could not be carried out, with the status and reason to return to the caller.
/// </summary>
public class MaxioBillingException : Exception
{
    public MaxioBillingException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}

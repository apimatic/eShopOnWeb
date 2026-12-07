using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// A failure that can be reported to the caller with a status and a reason.
/// </summary>
public sealed class StudioException : Exception
{
    public StudioException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}

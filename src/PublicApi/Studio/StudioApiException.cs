using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// A request the studio integration cannot carry out. The status is the 4xx (or provider failure) returned to the caller.
/// </summary>
public class StudioApiException : Exception
{
    public StudioApiException(int statusCode, string reason) : base(reason)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}

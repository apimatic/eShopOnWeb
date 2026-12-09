using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The app cannot carry out the request: answered as an HTTP status with a reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }

    public StudioException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

/// <summary>A write whose outcome could not be settled (the studio may or may not have acted).</summary>
public class StudioUnknownOutcomeException : Exception
{
    public StudioUnknownOutcomeException(Exception inner) : base("unknown outcome", inner) { }
}

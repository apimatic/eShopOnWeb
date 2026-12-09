using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>An outcome the application reports to the caller with a status and a reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }

    public StudioException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

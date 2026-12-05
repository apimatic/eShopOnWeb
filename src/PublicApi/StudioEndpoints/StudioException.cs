using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>A request the app cannot carry out; carries the status and reason the endpoint answers with.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }

    public StudioException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

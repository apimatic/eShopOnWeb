using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A request the app cannot carry out, with the HTTP status to answer and a caller-safe reason.</summary>
public class MaxioException : Exception
{
    public int StatusCode { get; }

    /// <summary>True when a write may have reached Maxio and could not be confirmed either way.</summary>
    public bool OutcomeUnknown { get; init; }

    public MaxioException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

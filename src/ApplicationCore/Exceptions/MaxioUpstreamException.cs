using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Thrown when the Maxio API returns an unexpected error (4xx/5xx) that the integration cannot
/// recover from. Carries the upstream status code so the API layer can map it to a response.
/// </summary>
public class MaxioUpstreamException : Exception
{
    public MaxioUpstreamException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}
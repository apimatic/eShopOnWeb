using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A request the app cannot carry out; the middleware answers with <see cref="StatusCode"/> and the message.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }

    public StudioException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

/// <summary>Mindbody answered with an error status: the call was refused.</summary>
public class MindbodyRefusedException : StudioException
{
    public int ProviderStatus { get; }
    public string? ProviderCode { get; }

    public MindbodyRefusedException(int providerStatus, string? code, string message, Exception? inner = null)
        : base(MapStatus(providerStatus), message, inner)
    {
        ProviderStatus = providerStatus;
        ProviderCode = code;
    }

    // Our credentials / quota are not the caller's fault; everything unmapped is an unknown, not a caller error.
    private static int MapStatus(int providerStatus) => providerStatus switch
    {
        400 or 404 or 409 or 422 => providerStatus,
        401 or 403 => 502,
        429 => 503,
        _ => 502,
    };
}

/// <summary>The connection failed (or the answer was unreadable) after Mindbody may have acted.</summary>
public class MindbodyUnknownOutcomeException : StudioException
{
    public MindbodyUnknownOutcomeException(string message, Exception? inner = null) : base(503, message, inner)
    {
    }
}

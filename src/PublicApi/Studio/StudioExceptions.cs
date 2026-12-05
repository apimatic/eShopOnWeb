using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The app cannot carry out the request: answered with this status and the reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }

    public StudioException(int statusCode, string reason, Exception? inner = null) : base(reason, inner)
    {
        StatusCode = statusCode;
    }
}

/// <summary>Mindbody refused the call with a 4xx whose meaning is in Code/Message.</summary>
public sealed class MindbodyRefusalException : Exception
{
    public int StatusCode { get; }
    public string Code { get; }

    public MindbodyRefusalException(int statusCode, string code, string message) : base(message)
    {
        StatusCode = statusCode;
        Code = code;
    }
}

/// <summary>
/// No usable answer from Mindbody (5xx, transport failure, timeout, unreadable body). For a write the
/// provider may have acted: the outcome is unknown and must be settled by a re-read.
/// </summary>
public sealed class MindbodyUnavailableException : Exception
{
    public MindbodyUnavailableException(string message, Exception? inner = null) : base(message, inner) { }
}

using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The app cannot carry out a request. Becomes <see cref="StatusCode"/> with the message as the reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }

    public StudioException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

/// <summary>A write to Mindbody got no usable answer: it may or may not have been applied.</summary>
public class StudioConnectionException : StudioException
{
    public StudioConnectionException(string message, Exception inner) : base(503, message, inner) { }
}

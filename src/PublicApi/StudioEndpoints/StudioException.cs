using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The app cannot carry out a request; becomes a 4xx (or 503) with a reason.</summary>
public sealed class StudioException : Exception
{
    public int Status { get; }
    public string Code { get; }

    public StudioException(int status, string code, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
        Code = code;
    }
}

/// <summary>A write whose connection failed after Mindbody may have acted.</summary>
public sealed class UnknownOutcomeException : Exception
{
    public UnknownOutcomeException(Exception inner) : base("The outcome of the write is unknown.", inner) { }
}

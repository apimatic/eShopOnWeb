using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>An answer the studio endpoints give when a request cannot be carried out: a status and a reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }

    public StudioException(int statusCode, string reason, Exception? inner = null) : base(reason, inner)
    {
        StatusCode = statusCode;
    }
}

/// <summary>A write whose connection failed after the studio may have acted on it.</summary>
public sealed class WriteOutcomeUnknownException : Exception
{
    public WriteOutcomeUnknownException(Exception inner) : base("The outcome of the write is unknown.", inner) { }
}

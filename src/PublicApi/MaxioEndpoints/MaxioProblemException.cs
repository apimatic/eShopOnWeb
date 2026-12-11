using System;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

/// <summary>The app cannot carry out the request: becomes a 4xx/5xx answer with a reason.</summary>
public class MaxioProblemException : Exception
{
    public int Status { get; }

    public MaxioProblemException(int status, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
    }
}

/// <summary>A write's connection failed after Maxio may have acted. Settled by the write's caller.</summary>
public sealed class MaxioUnknownOutcomeException : Exception
{
    public MaxioUnknownOutcomeException(Exception inner) : base("unknown outcome", inner) { }
}

using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// A failure that should be reported to the API caller with a reason.
/// A caller error keeps its 4xx status; an upstream/transport failure becomes 502.
/// </summary>
public sealed class MaxioApiException : Exception
{
    public MaxioApiException(int statusCode, string message, bool transient = false) : base(message)
    {
        StatusCode = statusCode;
        Transient = transient;
    }

    public int StatusCode { get; }

    public bool Transient { get; }

    public bool IsCallerError => StatusCode is >= 400 and < 500;
}

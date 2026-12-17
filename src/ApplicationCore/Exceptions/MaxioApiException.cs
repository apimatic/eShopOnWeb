using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class MaxioApiException : Exception
{
    public int UpstreamStatusCode { get; }
    public IReadOnlyList<string> Errors { get; }

    public MaxioApiException(int upstreamStatusCode, string message, IReadOnlyList<string>? errors = null, Exception? innerException = null)
        : base(message, innerException)
    {
        UpstreamStatusCode = upstreamStatusCode;
        Errors = errors ?? Array.Empty<string>();
    }
}

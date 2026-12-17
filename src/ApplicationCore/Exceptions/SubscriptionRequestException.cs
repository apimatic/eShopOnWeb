using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public sealed class SubscriptionRequestException : Exception
{
    public int StatusCode { get; }
    public IReadOnlyList<string> Errors { get; }

    public SubscriptionRequestException(int statusCode, string message, IReadOnlyList<string>? errors = null)
        : base(message)
    {
        StatusCode = statusCode;
        Errors = errors ?? Array.Empty<string>();
    }
}

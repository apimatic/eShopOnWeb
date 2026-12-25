using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioApiException : Exception
{
    public MaxioApiException(string operation, int statusCode, IReadOnlyList<string>? errors = null)
        : base($"Maxio operation '{operation}' failed with HTTP status {statusCode}.")
    {
        Operation = operation;
        StatusCode = statusCode;
        Errors = errors ?? Array.Empty<string>();
    }

    public string Operation { get; }
    public int StatusCode { get; }
    public IReadOnlyList<string> Errors { get; }
}

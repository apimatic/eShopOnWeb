using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;

public sealed class MaxioException : Exception
{
    public string Operation { get; }
    public HttpStatusCode? StatusCode { get; }

    internal MaxioException(string operation, HttpStatusCode? statusCode = null)
        : base(statusCode.HasValue
            ? $"Maxio {operation} failed (HTTP {(int)statusCode.Value})."
            : $"Maxio {operation} failed.")
    {
        Operation = operation;
        StatusCode = statusCode;
    }
}

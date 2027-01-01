using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, string operation, IReadOnlyList<string>? validationErrors = null)
        : base($"Maxio request '{operation}' failed with HTTP {(int)statusCode}.")
    {
        StatusCode = statusCode;
        Operation = operation;
        ValidationErrors = validationErrors ?? Array.Empty<string>();
    }

    public HttpStatusCode StatusCode { get; }
    public string Operation { get; }
    public IReadOnlyList<string> ValidationErrors { get; }
}


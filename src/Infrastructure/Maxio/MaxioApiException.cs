using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, string responseBody, IReadOnlyList<string> errors, string message)
        : base(message)
    {
        StatusCode = statusCode;
        ResponseBody = responseBody;
        Errors = errors;
    }

    public HttpStatusCode StatusCode { get; }
    public string ResponseBody { get; }
    public IReadOnlyList<string> Errors { get; }
}

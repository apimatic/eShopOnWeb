using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioApiException : Exception
{
    public MaxioApiException(int statusCode, string responseBody, IReadOnlyList<string> errors, string message)
        : base(message)
    {
        StatusCode = statusCode;
        ResponseBody = responseBody;
        Errors = errors;
    }

    public int StatusCode { get; }
    public string ResponseBody { get; }
    public IReadOnlyList<string> Errors { get; }
}

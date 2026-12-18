using System.Collections.Generic;
using System.Net;
using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, string message, IReadOnlyList<string>? errors = null, string? responseBody = null)
        : base(message)
    {
        StatusCode = statusCode;
        Errors = errors ?? new List<string>();
        ResponseBody = responseBody;
    }

    public HttpStatusCode StatusCode { get; }
    public IReadOnlyList<string> Errors { get; }
    public string? ResponseBody { get; }

    public bool IsDuplicateConflict => StatusCode == HttpStatusCode.Conflict;
}

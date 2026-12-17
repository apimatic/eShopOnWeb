using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, IReadOnlyList<string> errors, string responseBody, string requestDescription)
        : base(BuildMessage(statusCode, errors, requestDescription))
    {
        StatusCode = statusCode;
        Errors = errors;
        ResponseBody = responseBody;
        RequestDescription = requestDescription;
    }

    public HttpStatusCode StatusCode { get; }
    public IReadOnlyList<string> Errors { get; }
    public string ResponseBody { get; }
    public string RequestDescription { get; }

    private static string BuildMessage(HttpStatusCode statusCode, IReadOnlyList<string> errors, string requestDescription)
    {
        var detail = errors.Count > 0 ? string.Join("; ", errors) : "Maxio API request failed.";
        return $"Maxio API {(int)statusCode} ({statusCode}) for {requestDescription}: {detail}";
    }
}

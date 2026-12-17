using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class ApiException : Exception
{
    public ApiException(int statusCode, string message, string? code = null, string? debugId = null)
        : base(message)
    {
        StatusCode = statusCode;
        Code = code;
        DebugId = debugId;
    }

    public int StatusCode { get; }
    public string? Code { get; }
    public string? DebugId { get; }
}

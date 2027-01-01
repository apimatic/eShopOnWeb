using System;
using System.Net;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioRequestException : Exception
{
    internal MaxioRequestException(HttpStatusCode? statusCode = null, bool configurationError = false)
        : base("The Maxio billing request could not be completed.")
    {
        StatusCode = statusCode;
        ConfigurationError = configurationError;
    }

    public HttpStatusCode? StatusCode { get; }
    public bool ConfigurationError { get; }

    public bool IsTransient => !ConfigurationError &&
        (StatusCode is null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests ||
         (int)StatusCode >= 500);
}

using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public class MaxioBillingException : Exception
{
    public int StatusCode { get; }
    public IReadOnlyList<string> Errors { get; }
    public string? ResponseBody { get; }

    public MaxioBillingException(
        string message,
        int statusCode,
        IEnumerable<string>? errors = null,
        string? responseBody = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        Errors = errors is null ? Array.Empty<string>() : new List<string>(errors);
        ResponseBody = responseBody;
    }
}

public class SubscriptionRequestException : Exception
{
    public SubscriptionRequestException(string message) : base(message)
    {
    }
}

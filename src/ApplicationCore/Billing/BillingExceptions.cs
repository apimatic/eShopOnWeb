using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public class BillingConfigurationException : Exception
{
    public BillingConfigurationException(string message) : base(message)
    {
    }
}

public class BillingValidationException : Exception
{
    public BillingValidationException(string message) : base(message)
    {
    }
}

public class MaxioApiException : Exception
{
    public MaxioApiException(int statusCode, IReadOnlyList<string> errors, string operation, Exception? innerException = null)
        : base($"{operation} failed with Maxio status {statusCode}: {(errors.Count > 0 ? string.Join(" ", errors) : "Unknown error")}", innerException)
    {
        StatusCode = statusCode;
        Errors = errors;
        Operation = operation;
    }

    public int StatusCode { get; }
    public IReadOnlyList<string> Errors { get; }
    public string Operation { get; }
}

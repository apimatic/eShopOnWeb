using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public class MaxioConfigurationException : Exception
{
    public MaxioConfigurationException(string message) : base(message)
    {
    }
}

public class MaxioPlanNotFoundException : Exception
{
    public MaxioPlanNotFoundException(string message) : base(message)
    {
    }
}

public class MaxioApiException : Exception
{
    public MaxioApiException(int statusCode, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}

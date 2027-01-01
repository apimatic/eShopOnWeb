using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioTransportException : Exception
{
    public MaxioTransportException(string operation)
        : base($"The Maxio Billing API operation '{operation}' could not reach the service.")
    {
        Operation = operation;
    }

    public string Operation { get; }
}

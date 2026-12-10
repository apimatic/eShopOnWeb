using System;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>A refusal that the API answers with a 4xx (or, for provider/infra faults, 5xx) status and a reason.</summary>
public class MaxioException : Exception
{
    public int StatusCode { get; }

    public MaxioException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

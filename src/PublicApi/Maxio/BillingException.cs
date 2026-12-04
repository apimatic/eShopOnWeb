using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A refusal the endpoint answers with a status and a reason.</summary>
public class BillingException : Exception
{
    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}

/// <summary>The write may have reached Maxio but its answer was lost; the caller settles by re-reading.</summary>
public class UnknownOutcomeException : BillingException
{
    public UnknownOutcomeException(Exception inner)
        : base(504, "Maxio did not answer in time; the outcome of this request is unknown.", inner)
    {
    }
}

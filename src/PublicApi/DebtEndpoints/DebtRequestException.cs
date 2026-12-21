using System;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>The debt manager cannot carry out the request; the endpoint answers with this 4xx status and reason.</summary>
public class DebtRequestException : Exception
{
    public DebtRequestException(int statusCode, string reason) : base(reason)
    {
        StatusCode = statusCode;
        Reason = reason;
    }

    public int StatusCode { get; }
    public string Reason { get; }
}

using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class BillingException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

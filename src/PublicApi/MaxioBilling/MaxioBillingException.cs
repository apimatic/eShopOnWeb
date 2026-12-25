using System;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

public sealed class MaxioBillingException : Exception
{
    public MaxioBillingException(int statusCode, string title, string detail, Exception? innerException = null)
        : base(detail, innerException)
    {
        StatusCode = statusCode;
        Title = title;
        Detail = detail;
    }

    public int StatusCode { get; }
    public string Title { get; }
    public string Detail { get; }
}

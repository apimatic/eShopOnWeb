using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The app (or Maxio) cannot carry out a request. <see cref="Status"/> is the status the caller gets;
/// <see cref="MaxioStatus"/> is what Maxio answered, when it answered.
/// </summary>
public class BillingException : Exception
{
    public int Status { get; }
    public HttpStatusCode? MaxioStatus { get; }

    public BillingException(int status, string message, HttpStatusCode? maxioStatus = null, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
        MaxioStatus = maxioStatus;
    }

    public bool IsMaxioNotFound => MaxioStatus == HttpStatusCode.NotFound;
    public bool IsMaxioStateRefusal => MaxioStatus == HttpStatusCode.UnprocessableEntity;
}

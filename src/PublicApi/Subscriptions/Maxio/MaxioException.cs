using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;

internal sealed class MaxioException : Exception
{
    public MaxioException(string operation, HttpStatusCode? upstreamStatus = null, bool rejected = false,
        bool unavailable = false)
        : base("Maxio could not complete the billing request.")
    {
        Operation = operation;
        UpstreamStatus = upstreamStatus;
        Rejected = rejected;
        Unavailable = unavailable;
    }

    public string Operation { get; }
    public HttpStatusCode? UpstreamStatus { get; }
    public bool Rejected { get; }
    public bool Unavailable { get; }
}

using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioFailure : Exception
{
    public MaxioFailure(HttpStatusCode? status = null, bool configurationMissing = false)
        : base("The Maxio request could not be completed.")
    {
        Status = status;
        ConfigurationMissing = configurationMissing;
    }

    public HttpStatusCode? Status { get; }
    public bool ConfigurationMissing { get; }
}

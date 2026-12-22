using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// The requested plan is not part of the configured Maxio product family, so it cannot be
/// subscribed to from this application.
/// </summary>
public class MaxioPlanNotFoundException : Exception
{
    public MaxioPlanNotFoundException(string planHandle)
        : base($"The plan '{planHandle}' is not available in the configured Maxio product family.")
    {
        PlanHandle = planHandle;
    }

    public string PlanHandle { get; }
}

/// <summary>
/// The Maxio integration has no usable configuration. The host still starts, but the subscription
/// endpoints report this rather than failing at request time with an opaque error.
/// </summary>
public class MaxioNotConfiguredException : Exception
{
    public MaxioNotConfiguredException()
        : base("The Maxio billing integration is not configured. Provide Maxio:ApiKey together with Maxio:Subdomain (or Maxio:BaseUrl) and Maxio:ProductFamilyHandle.")
    {
    }
}
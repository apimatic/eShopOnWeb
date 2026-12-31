using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class PlanNotFoundException : Exception
{
    public PlanNotFoundException(string planHandle)
        : base($"There is no subscription plan with handle '{planHandle}'.")
    {
    }
}

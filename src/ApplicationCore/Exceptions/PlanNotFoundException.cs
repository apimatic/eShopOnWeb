using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class PlanNotFoundException : Exception
{
    public PlanNotFoundException(string planHandle, bool catalogTruncated)
        : base(catalogTruncated
            ? $"Plan '{planHandle}' was not found among the plans that could be read; the catalog is larger than the supported size."
            : $"Plan '{planHandle}' is not an available subscription plan.")
    {
    }
}

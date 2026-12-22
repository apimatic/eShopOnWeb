using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Thrown when a requested plan (product handle) does not exist in the configured
/// Maxio product family, or has been archived.
/// </summary>
public class MaxioPlanNotFoundException : Exception
{
    public string PlanHandle { get; }

    public MaxioPlanNotFoundException(string planHandle)
        : base($"Plan '{planHandle}' was not found in the configured Maxio product family.")
    {
        PlanHandle = planHandle;
    }
}
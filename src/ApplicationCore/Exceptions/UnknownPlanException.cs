using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class UnknownPlanException : Exception
{
    public UnknownPlanException(string planHandle) : base($"'{planHandle}' is not an available subscription plan.")
    {
    }
}

using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class PlanNotOfferedException : Exception
{
    public PlanNotOfferedException(string message) : base(message)
    {
    }
}

using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class ShopperNotFoundException : Exception
{
    public ShopperNotFoundException() : base("The authenticated user no longer exists")
    {
    }
}

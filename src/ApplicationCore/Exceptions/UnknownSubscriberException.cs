using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>The access token names a user that does not exist (any more).</summary>
public class UnknownSubscriberException : Exception
{
    public UnknownSubscriberException() : base("The signed-in user account was not found.")
    {
    }
}

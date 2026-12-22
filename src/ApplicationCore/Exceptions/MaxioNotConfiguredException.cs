using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Raised when a Maxio-backed operation is attempted but the Maxio configuration
/// (Maxio:ApiKey plus Maxio:Subdomain or Maxio:BaseUrl) is incomplete.
/// </summary>
public class MaxioNotConfiguredException : Exception
{
    public MaxioNotConfiguredException(string message) : base(message)
    {
    }
}
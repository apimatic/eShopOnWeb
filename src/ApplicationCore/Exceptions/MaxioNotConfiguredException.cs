using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Thrown when the Maxio billing integration is required but its configuration (API key,
/// subdomain/base URL or product family handle) is missing.
/// </summary>
public class MaxioNotConfiguredException : Exception
{
    public MaxioNotConfiguredException(string missingSetting)
        : base($"The Maxio billing integration is not fully configured. Missing setting: '{missingSetting}'. " +
               "Provide it via the 'Maxio' configuration section (user-secrets in development).")
    {
    }
}
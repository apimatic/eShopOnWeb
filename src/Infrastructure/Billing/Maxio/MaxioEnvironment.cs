using System;
using MaxioAdvancedBilling.Servers;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

internal static class MaxioEnvironment
{
    /// <summary>Maps the <c>Maxio:Environment</c> setting onto the SDK's server environment; null when unrecognised.</summary>
    public static ServerEnvironment? TryParse(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? ServerEnvironment.Us
            : value.Trim().ToUpperInvariant() switch
            {
                "US" => ServerEnvironment.Us,
                "EU" => ServerEnvironment.Eu,
                _ => null,
            };
}

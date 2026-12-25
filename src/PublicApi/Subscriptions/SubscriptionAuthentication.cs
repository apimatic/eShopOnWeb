using System;
using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal static class SubscriptionAuthentication
{
    public const string Scheme = "SubscriptionBearer";

    public static SymmetricSecurityKey CreateKey(IConfiguration config, IHostEnvironment environment)
    {
        const string name = "Jwt:SubscriptionSigningKey";
        var value = config[name];
        if (value is null && (environment.IsDevelopment() || environment.IsEnvironment("Testing")))
            return new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32));

        Span<byte> decoded = stackalloc byte[64];
        if (value is not null && Convert.TryFromBase64String(value, decoded, out var count) && count >= 32)
            return new SymmetricSecurityKey(decoded[..count].ToArray());

        throw new InvalidOperationException($"{name} must be a base64-encoded secret of 32–64 bytes.");
    }
}

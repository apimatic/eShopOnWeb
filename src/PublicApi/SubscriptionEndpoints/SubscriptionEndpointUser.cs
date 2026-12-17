using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointUser
{
    public static Task<SubscriptionUser?> ResolveAsync(IHttpContextAccessor httpContextAccessor)
    {
        var userName = httpContextAccessor.HttpContext?.User?.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return Task.FromResult<SubscriptionUser?>(null);
        }

        var normalizedUserName = userName.Trim().ToLowerInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalizedUserName));
        var stableKey = Convert.ToHexString(hash).ToLowerInvariant();

        return Task.FromResult<SubscriptionUser?>(
            new SubscriptionUser(stableKey, normalizedUserName));
    }
}

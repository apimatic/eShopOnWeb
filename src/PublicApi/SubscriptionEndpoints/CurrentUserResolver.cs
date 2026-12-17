using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class CurrentUserResolver : ICurrentUserResolver
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CurrentUserResolver(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public Task<BillingCustomer?> ResolveAsync(CancellationToken cancellationToken = default)
    {
        var principal = _httpContextAccessor.HttpContext?.User;
        if (principal?.Identity?.IsAuthenticated != true)
        {
            return Task.FromResult<BillingCustomer?>(null);
        }

        var userName = principal.FindFirstValue(ClaimTypes.Name)
            ?? principal.FindFirstValue("unique_name")
            ?? principal.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? principal.Identity.Name;

        if (string.IsNullOrWhiteSpace(userName))
        {
            return Task.FromResult<BillingCustomer?>(null);
        }

        var normalizedUserName = userName.Trim();
        var email = normalizedUserName.Contains('@')
            ? normalizedUserName
            : $"{normalizedUserName}@eshoponweb.local";

        var localPart = email.Split('@')[0];
        var parts = localPart.Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
        var firstName = parts.Length > 0 ? parts[0] : localPart;
        var lastName = parts.Length > 1 ? parts[1] : "eShopOnWeb";
        var reference = $"eshoponweb:{normalizedUserName.ToLowerInvariant()}";

        return Task.FromResult<BillingCustomer?>(
            new BillingCustomer(normalizedUserName, reference, firstName, lastName, email));
    }
}

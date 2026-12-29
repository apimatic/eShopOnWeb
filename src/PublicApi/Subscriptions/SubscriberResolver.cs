using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Turns the JWT principal into the Maxio subscriber identity. The token only carries the user name.</summary>
public class SubscriberResolver
{
    private readonly UserManager<ApplicationUser> _users;

    public SubscriberResolver(UserManager<ApplicationUser> users) => _users = users;

    public async Task<SubscriberIdentity> ResolveAsync(ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name;
        var user = string.IsNullOrEmpty(name) ? null : await _users.FindByNameAsync(name);
        if (user is null)
            throw new SubscriptionException(SubscriptionFailure.NotFound, "User not found.");
        if (string.IsNullOrWhiteSpace(user.Email))
            throw new SubscriptionException(SubscriptionFailure.Invalid, "The account has no email address; billing needs one.");

        var local = user.Email.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', '+' }, System.StringSplitOptions.RemoveEmptyEntries);
        var first = parts.Length > 0 ? Cap(parts[0]) : "Shopper";
        var last = parts.Length > 1 ? Cap(string.Join(' ', parts[1..])) : "Customer";
        return new SubscriberIdentity(user.Id, user.Email, first, last);
    }

    private static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}

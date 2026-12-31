using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriberResolver
{
    /// <summary>
    /// The shopper named by the validated token, or null when that account no longer exists. Nothing the
    /// client sends in the request can choose whose billing account is used.
    /// </summary>
    public static async Task<Subscriber?> GetSubscriberAsync(this HttpContext context)
    {
        var userName = context.User.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var users = context.RequestServices.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await users.FindByNameAsync(userName);

        return user is null ? null : new Subscriber(user.UserName ?? userName, user.Email ?? userName);
    }
}

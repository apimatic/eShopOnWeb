using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.MaxioBilling.Models;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Maps Maxio billing models to the PublicApi DTOs and resolves the JWT caller to the
/// eShopOnWeb identity account used by the billing service.
/// </summary>
public static class SubscriptionMappings
{
    public static SubscriptionPlanDto ToDto(SubscriptionPlanInfo plan) => new()
    {
        Id = plan.Id,
        Handle = plan.Handle,
        Name = plan.Name,
        Description = plan.Description,
        PriceInCents = plan.PriceInCents,
        Interval = plan.Interval,
        IntervalUnit = plan.IntervalUnit,
        RequireCreditCard = plan.RequireCreditCard,
    };

    public static SubscriptionDto ToDto(SubscriptionInfo subscription) => new()
    {
        Id = subscription.Id,
        State = subscription.State,
        PlanHandle = subscription.PlanHandle,
        PlanName = subscription.PlanName,
        PriceInCents = subscription.PriceInCents,
        Interval = subscription.Interval,
        IntervalUnit = subscription.IntervalUnit,
        Currency = subscription.Currency,
        CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        NextBillingAt = subscription.NextBillingAt,
        CreatedAt = subscription.CreatedAt,
        CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod,
    };

    /// <summary>
    /// Resolves the authenticated caller (JWT "name" claim = user name) to the identity
    /// account, returning null when the account no longer exists.
    /// </summary>
    public static async Task<SubscriptionUserInfo?> ResolveUserAsync(
        UserManager<ApplicationUser> userManager,
        ClaimsPrincipal principal)
    {
        var userName = principal.Identity?.Name;
        if (string.IsNullOrEmpty(userName))
        {
            return null;
        }

        var account = await userManager.FindByNameAsync(userName);
        if (account is null)
        {
            return null;
        }

        return new SubscriptionUserInfo(account.Id, account.Email ?? account.UserName);
    }
}
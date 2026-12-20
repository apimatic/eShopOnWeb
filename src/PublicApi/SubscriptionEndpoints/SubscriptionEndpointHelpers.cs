using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.eShopWeb.ApplicationCore.Models.SubscriptionBilling;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.SubscriptionBilling;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointHelpers
{
    /// <summary>
    /// The PublicApi token contains the user name claim only. Look up the identity
    /// to get a stable id for the Maxio customer reference and a billing email.
    /// </summary>
    public static async Task<SubscriptionOwner?> ResolveOwnerAsync(HttpContext context)
    {
        // Endpoints are registered once at startup; resolve scoped Identity services
        // from the current request to avoid a captive DbContext.
        var userManager = context.RequestServices.GetRequiredService<UserManager<ApplicationUser>>();
        var userName = context.User.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var user = await userManager.FindByNameAsync(userName);
        if (user is null)
        {
            return null;
        }

        var email = string.IsNullOrWhiteSpace(user.Email) ? userName : user.Email;
        var localPart = email.Split('@')[0];
        var firstName = new string(localPart.Where(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_').ToArray());
        if (firstName.Length == 0)
        {
            firstName = "Shopper";
        }

        return new SubscriptionOwner(
            $"eshoponweb:user:{user.Id}",
            email,
            firstName[..Math.Min(firstName.Length, 30)],
            "Customer");
    }

    public static SubscriptionDto ToDto(SubscriptionDetails details) => new()
    {
        Id = details.Id,
        Reference = details.Reference,
        CustomerId = details.CustomerId,
        PlanHandle = details.PlanHandle,
        PlanName = details.PlanName,
        PriceInCents = details.PriceInCents,
        State = details.State,
        NextBillingDate = details.NextBillingDate,
        PaymentCollectionMethod = details.PaymentCollectionMethod
    };

    public static IResult FromBillingException(MaxioApiException exception) =>
        exception.IsNotFound
            ? Results.NotFound(new { error = exception.Message })
            : Results.Json(new { error = exception.Message }, statusCode: StatusCodes.Status502BadGateway);

    public static SubscriptionPlanDto ToDto(SubscriptionPlan plan) => new()
    {
        Handle = plan.Handle,
        Name = plan.Name,
        Description = plan.Description,
        PriceInCents = plan.PriceInCents,
        Interval = plan.Interval,
        IntervalUnit = plan.IntervalUnit,
        RequiresPaymentMethod = plan.RequiresPaymentMethod
    };
}

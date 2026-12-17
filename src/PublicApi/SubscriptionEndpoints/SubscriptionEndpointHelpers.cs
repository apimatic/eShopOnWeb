using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointHelpers
{
    public static string? ResolveUsername(ClaimsPrincipal principal)
    {
        var username = principal.Identity?.Name;
        if (!string.IsNullOrWhiteSpace(username))
        {
            return username;
        }

        return principal.FindFirst(ClaimTypes.Name)?.Value
            ?? principal.FindFirst("unique_name")?.Value
            ?? principal.FindFirst("name")?.Value
            ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    }

    public static async Task<BillingCustomerProfile?> ResolveCustomerProfileAsync(
        ClaimsPrincipal principal,
        UserManager<ApplicationUser> userManager,
        CancellationToken cancellationToken = default)
    {
        var username = ResolveUsername(principal);
        if (string.IsNullOrWhiteSpace(username))
        {
            return null;
        }

        var user = await userManager.FindByNameAsync(username)
            ?? await userManager.FindByEmailAsync(username);
        if (user is null)
        {
            return null;
        }

        var email = string.IsNullOrWhiteSpace(user.Email) ? username : user.Email!;
        var givenName = principal.FindFirst("given_name")?.Value
            ?? principal.FindFirst(ClaimTypes.GivenName)?.Value;
        var familyName = principal.FindFirst("family_name")?.Value
            ?? principal.FindFirst(ClaimTypes.Surname)?.Value;
        var (firstFromEmail, lastFromEmail) = SplitEmailLocalPart(email);

        return new BillingCustomerProfile(
            user.Id,
            email,
            string.IsNullOrWhiteSpace(givenName) ? firstFromEmail : givenName.Trim(),
            string.IsNullOrWhiteSpace(familyName) ? lastFromEmail : familyName.Trim());
    }

    public static IResult ToErrorResult(BillingException exception)
    {
        var statusCode = exception.ErrorType switch
        {
            BillingErrorType.Configuration => StatusCodes.Status503ServiceUnavailable,
            BillingErrorType.InvalidRequest => StatusCodes.Status400BadRequest,
            BillingErrorType.NotFound => StatusCodes.Status404NotFound,
            BillingErrorType.Unprocessable => StatusCodes.Status422UnprocessableEntity,
            _ => StatusCodes.Status502BadGateway
        };

        return Results.Json(
            new ErrorDetails { StatusCode = statusCode, Message = exception.Message },
            statusCode: statusCode);
    }

    public static IResult Unauthorized(string message)
    {
        return Results.Json(
            new ErrorDetails { StatusCode = StatusCodes.Status401Unauthorized, Message = message },
            statusCode: StatusCodes.Status401Unauthorized);
    }

    public static IResult BadRequest(string message)
    {
        return Results.Json(
            new ErrorDetails { StatusCode = StatusCodes.Status400BadRequest, Message = message },
            statusCode: StatusCodes.Status400BadRequest);
    }

    public static SubscriptionPlanDto ToDto(this SubscriptionPlan plan)
    {
        return new SubscriptionPlanDto
        {
            Id = plan.Id,
            Handle = plan.Handle,
            Name = plan.Name,
            Description = plan.Description,
            PriceInCents = plan.PriceInCents,
            Price = plan.Price,
            Interval = plan.Interval,
            IntervalUnit = plan.IntervalUnit,
            IsDefault = plan.IsDefault
        };
    }

    public static SubscriptionDto ToDto(this BillingSubscription subscription)
    {
        return new SubscriptionDto
        {
            Id = subscription.Id,
            Reference = subscription.Reference,
            State = subscription.State,
            CustomerId = subscription.CustomerId,
            PlanId = subscription.PlanId,
            PlanHandle = subscription.PlanHandle,
            PlanName = subscription.PlanName,
            PriceInCents = subscription.PriceInCents,
            Price = subscription.Price,
            Interval = subscription.Interval,
            IntervalUnit = subscription.IntervalUnit,
            NextBillingDate = subscription.NextBillingDate,
            CurrentPeriodStartsAt = subscription.CurrentPeriodStartsAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CreatedAt = subscription.CreatedAt,
            ActivatedAt = subscription.ActivatedAt,
            CanceledAt = subscription.CanceledAt
        };
    }

    private static (string FirstName, string LastName) SplitEmailLocalPart(string email)
    {
        var atIndex = email.IndexOf('@');
        var localPart = atIndex > 0 ? email[..atIndex] : email;
        var parts = localPart.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length >= 2)
        {
            return (parts[0], string.Join(' ', parts.Skip(1)));
        }

        return (string.IsNullOrWhiteSpace(localPart) ? "eShop" : localPart, "Customer");
    }
}

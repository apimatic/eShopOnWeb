using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the calling shopper to a plan. Ensures a Maxio customer exists for the user, then enrolls it.
/// Idempotent per (user, plan): a repeat, a double-click or a retry after a dropped connection returns the
/// same subscription (200) instead of creating another one; the call that created it answers 201.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionBillingService>
{
    private const int MaxNameLength = 100;
    private const int MaxPlanHandleLength = 255;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, HttpContext httpContext, UserManager<ApplicationUser> userManager,
                ISubscriptionBillingService billing) =>
            {
                var userName = CallerIdentity.UserName(httpContext.User);
                var user = userName is null ? null : await userManager.FindByNameAsync(userName);
                if (userName is null || user is null)
                {
                    return Results.Unauthorized();
                }

                request.UserName = userName;
                request.Email = string.IsNullOrWhiteSpace(user.Email) ? userName : user.Email;
                request.RequestAborted = httpContext.RequestAborted;
                return await HandleAsync(request, billing);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces<ErrorDetails>(StatusCodes.Status400BadRequest)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionBillingService billing)
    {
        var planHandle = request.PlanHandle?.Trim();
        if (string.IsNullOrEmpty(planHandle) || planHandle.Length > MaxPlanHandleLength)
        {
            throw new BillingException(BillingFailureKind.InvalidRequest, "planHandle is required (see GET /api/subscription-plans).");
        }

        var firstName = request.FirstName?.Trim();
        var lastName = request.LastName?.Trim();
        if (firstName?.Length > MaxNameLength || lastName?.Length > MaxNameLength)
        {
            throw new BillingException(BillingFailureKind.InvalidRequest, $"firstName and lastName must be at most {MaxNameLength} characters.");
        }

        // Maxio requires a first and last name for a customer; eShopOnWeb stores neither, so fall back to the
        // e-mail's local part and a fixed last name when the caller does not supply them.
        var subscriber = new Subscriber(
            request.UserName,
            request.Email,
            string.IsNullOrEmpty(firstName) ? LocalPart(request.Email) : firstName,
            string.IsNullOrEmpty(lastName) ? "eShopOnWeb Shopper" : lastName);

        var outcome = await billing.SubscribeAsync(subscriber, planHandle, request.RequestAborted);

        var response = new CreateSubscriptionResponse(request.CorrelationId())
        {
            Created = outcome.Created,
            Subscription = SubscriptionDto.From(outcome.Subscription),
        };

        return outcome.Created
            ? Results.Created("api/my-subscriptions", response)
            : Results.Ok(response);
    }

    private static string LocalPart(string email)
    {
        var at = email.IndexOf('@');
        var local = at > 0 ? email[..at] : email;
        return local.Length > MaxNameLength ? local[..MaxNameLength] : local;
    }
}

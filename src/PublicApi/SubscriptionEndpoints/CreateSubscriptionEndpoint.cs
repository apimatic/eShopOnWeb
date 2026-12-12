using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to a plan. Safe to repeat: a double-click, a retry or two tabs
/// all end in the one subscription the billing system holds (201 when this request created it, 200 when it existed).
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, HttpContext>
{
    private readonly ISubscriptionBillingService _billing;

    public CreateSubscriptionEndpoint(ISubscriptionBillingService billing)
    {
        _billing = billing;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, HttpContext context) =>
            {
                return await HandleAsync(request, context);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces<BillingErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<BillingErrorResponse>(StatusCodes.Status409Conflict)
            .Produces<BillingErrorResponse>(StatusCodes.Status422UnprocessableEntity)
            .Produces<BillingErrorResponse>(StatusCodes.Status502BadGateway)
            .Produces<BillingErrorResponse>(StatusCodes.Status503ServiceUnavailable)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, HttpContext context)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());

        var planHandle = request.PlanHandle?.Trim();
        if (string.IsNullOrEmpty(planHandle))
        {
            return BillingResults.BadRequest("'planHandle' is required. Pick one from GET /api/subscription-plans.");
        }

        // Identity comes from the token only.
        var userName = context.User.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return Results.Unauthorized();
        }

        var email = await ResolveEmailAsync(context, userName);
        if (email is null)
        {
            return BillingResults.BadRequest("Your account has no email address, which billing requires.");
        }

        try
        {
            var result = await _billing.SubscribeAsync(new BillingShopper(userName, email), planHandle, context.RequestAborted);
            response.Subscription = SubscriptionDto.From(result.Subscription);
            response.Created = result.Created;
            return result.Created
                ? Results.Created("api/my-subscriptions", response)
                : Results.Ok(response);
        }
        catch (BillingException ex)
        {
            return BillingResults.From(ex, context);
        }
    }

    private static async Task<string?> ResolveEmailAsync(HttpContext context, string userName)
    {
        var userManager = context.RequestServices.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await userManager.FindByNameAsync(userName);
        if (!string.IsNullOrWhiteSpace(user?.Email))
        {
            return user.Email;
        }

        // eShopOnWeb user names are email addresses; accept the claim when it is one.
        return userName.Contains('@') ? userName : null;
    }
}

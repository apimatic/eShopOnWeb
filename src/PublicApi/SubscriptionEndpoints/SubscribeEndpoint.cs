using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a Maxio subscription plan
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, HttpContext, SubscribeRequest, IMaxioSubscriptionService>
{
    private readonly UserManager<ApplicationUser> _userManager;

    public SubscribeEndpoint(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, SubscribeRequest request, IMaxioSubscriptionService subscriptionService) =>
            {
                return await HandleAsync(httpContext, request, subscriptionService);
            })
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .Produces<SubscribeResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(HttpContext httpContext, SubscribeRequest request, IMaxioSubscriptionService subscriptionService)
    {
        var planHandle = !string.IsNullOrWhiteSpace(request.PlanHandle)
            ? request.PlanHandle.Trim()
            : request.ProductHandle?.Trim();

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            return Results.BadRequest(new { error = "planHandle is required." });
        }

        var customer = await SubscriptionUserResolver.ResolveAsync(httpContext.User, _userManager);
        var (subscription, created) = await subscriptionService.SubscribeAsync(
            customer, planHandle, httpContext.RequestAborted);

        var response = new SubscribeResponse
        {
            Subscription = SubscriptionDtoMapper.Map(subscription)
        };

        return created
            ? Results.Created("/api/my-subscriptions", response)
            : Results.Ok(response);
    }
}

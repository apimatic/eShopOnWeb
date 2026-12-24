using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to a recurring plan.
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, ISubscriptionService>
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
            (SubscribeRequest? request, ClaimsPrincipal user, ISubscriptionService subscriptionService, CancellationToken cancellationToken) =>
            {
                request ??= new SubscribeRequest();
                request.UserName = user.Identity?.Name;
                request.CancellationToken = cancellationToken;
                return await HandleAsync(request, subscriptionService);
            })
            .Produces<SubscribeResponse>(StatusCodes.Status200OK)
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, ISubscriptionService subscriptionService)
    {
        if (string.IsNullOrWhiteSpace(request.UserName))
        {
            return Results.Unauthorized();
        }

        var applicationUser = await _userManager.FindByNameAsync(request.UserName);
        if (applicationUser is null)
        {
            return Results.Unauthorized();
        }

        var subscriptionUser = new SubscriptionUser(
            applicationUser.Id,
            applicationUser.UserName ?? request.UserName,
            applicationUser.Email ?? applicationUser.UserName ?? request.UserName);

        var enrollment = await subscriptionService.SubscribeAsync(
            subscriptionUser,
            request.PlanHandle,
            request.CancellationToken);

        var response = new SubscribeResponse(request.CorrelationId())
        {
            Created = enrollment.WasCreated,
            Subscription = SubscriptionDto.FromSubscription(enrollment.Subscription)
        };

        return enrollment.WasCreated
            ? Results.Created("/api/my-subscriptions", response)
            : Results.Ok(response);
    }
}

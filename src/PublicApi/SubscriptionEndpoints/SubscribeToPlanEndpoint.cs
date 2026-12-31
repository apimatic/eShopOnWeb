using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscribeToPlanEndpoint : IEndpoint<IResult, SubscribeToPlanRequest, MaxioSubscriptionBillingService>
{
    private readonly IHttpContextAccessor _contextAccessor;

    public SubscribeToPlanEndpoint(IHttpContextAccessor contextAccessor)
    {
        _contextAccessor = contextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeToPlanRequest request,
                MaxioSubscriptionBillingService billingService) =>
            {
                return await HandleAsync(request, billingService);
            })
            .Produces<SubscriptionOperationResponse>(StatusCodes.Status201Created)
            .Produces<SubscriptionOperationResponse>(StatusCodes.Status202Accepted)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        SubscribeToPlanRequest request,
        MaxioSubscriptionBillingService billingService)
    {
        var context = _contextAccessor.HttpContext;
        if (context is null)
        {
            return Results.Unauthorized();
        }

        var userManager = context.RequestServices.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await SubscriptionEndpointErrors.FindCurrentUserAsync(context.User, userManager);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            var result = await billingService.SubscribeAsync(
                user,
                request.ProductHandle ?? string.Empty,
                context?.RequestAborted ?? CancellationToken.None);
            if (result.IsPending)
            {
                return Results.Accepted("/api/my-subscriptions", result);
            }

            return result.IsReplay
                ? Results.Ok(result)
                : Results.Created("/api/my-subscriptions", result);
        }
        catch (MaxioBillingException exception)
        {
            return SubscriptionEndpointErrors.ToProblem(exception);
        }
    }
}

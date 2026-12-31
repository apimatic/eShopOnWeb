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

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, MaxioSubscriptionBillingService>
{
    private readonly IHttpContextAccessor _contextAccessor;

    public MySubscriptionsEndpoint(IHttpContextAccessor contextAccessor)
    {
        _contextAccessor = contextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (MaxioSubscriptionBillingService billingService) =>
            {
                return await HandleAsync(billingService);
            })
            .Produces<MySubscriptionsResponse>()
            .Produces<MySubscriptionsResponse>(StatusCodes.Status202Accepted)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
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
            var result = await billingService.GetMySubscriptionsAsync(user, context?.RequestAborted ?? CancellationToken.None);
            return result.IsPending
                ? Results.Accepted("/api/my-subscriptions", result)
                : Results.Ok(result);
        }
        catch (MaxioBillingException exception)
        {
            return SubscriptionEndpointErrors.ToProblem(exception);
        }
    }
}

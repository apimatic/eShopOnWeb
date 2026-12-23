using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, UserManager<ApplicationUser>, SubscriptionBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public MySubscriptionsEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (UserManager<ApplicationUser> userManager, SubscriptionBillingService billingService) => HandleAsync(userManager, billingService))
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(UserManager<ApplicationUser> userManager, SubscriptionBillingService billingService)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        var user = await CreateSubscriptionEndpoint.ResolveUserAsync(httpContext?.User, userManager);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            var cancellationToken = httpContext?.RequestAborted ?? CancellationToken.None;
            return Results.Ok(await billingService.GetMySubscriptionsAsync(user, cancellationToken));
        }
        catch (MaxioBillingException ex)
        {
            return Results.Problem(statusCode: ex.StatusCode, detail: ex.PublicMessage);
        }
    }
}

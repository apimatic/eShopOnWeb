using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, ISubscriptionBillingService>
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public MySubscriptionsEndpoint(UserManager<ApplicationUser> userManager, IHttpContextAccessor httpContextAccessor)
    {
        _userManager = userManager;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                (ISubscriptionBillingService service) => await HandleAsync(service))
            .Produces<System.Collections.Generic.IReadOnlyList<Microsoft.eShopWeb.ApplicationCore.DTOs.SubscriptionDto>>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ISubscriptionBillingService service)
    {
        var context = _httpContextAccessor.HttpContext;
        if (context is null)
            return Results.Unauthorized();

        var user = await SubscriptionEndpointSupport.GetCallerAsync(context.User, _userManager);
        if (user is null)
            return Results.Unauthorized();

        try
        {
            var subscriptions = await service.GetMySubscriptionsAsync(user.Id, context.RequestAborted);
            return Results.Ok(subscriptions);
        }
        catch (SubscriptionBillingException error)
        {
            return SubscriptionEndpointSupport.BillingError(error);
        }
    }
}

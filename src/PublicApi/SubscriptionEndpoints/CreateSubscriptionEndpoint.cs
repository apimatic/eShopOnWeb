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

public sealed class CreateSubscriptionEndpoint : IEndpoint<IResult, SubscribeRequest, ISubscriptionBillingService>
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CreateSubscriptionEndpoint(UserManager<ApplicationUser> userManager, IHttpContextAccessor httpContextAccessor)
    {
        _userManager = userManager;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                (SubscribeRequest request, ISubscriptionBillingService service) => await HandleAsync(request, service))
            .Produces<Microsoft.eShopWeb.ApplicationCore.DTOs.SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        SubscribeRequest request,
        ISubscriptionBillingService service)
    {
        var context = _httpContextAccessor.HttpContext;
        if (context is null)
            return Results.Unauthorized();

        var user = await SubscriptionEndpointSupport.GetCallerAsync(context.User, _userManager);
        if (user is null)
            return Results.Unauthorized();

        try
        {
            var subscription = await service.SubscribeAsync(
                user.Id,
                user.Email,
                request.ProductHandle ?? string.Empty,
                context.RequestAborted);
            return Results.Ok(subscription);
        }
        catch (SubscriptionBillingException error)
        {
            return SubscriptionEndpointSupport.BillingError(error);
        }
    }
}

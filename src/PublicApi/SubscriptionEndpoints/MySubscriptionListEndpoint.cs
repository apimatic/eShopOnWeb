using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the subscriptions owned by the authenticated shopper.</summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, MySubscriptionListRequest, IMaxioSubscriptionService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public MySubscriptionListEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (IMaxioSubscriptionService billing) =>
            {
                return await HandleAsync(new MySubscriptionListRequest(), billing);
            })
            .Produces<MySubscriptionListResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(MySubscriptionListRequest request, IMaxioSubscriptionService billing)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        if (httpContext is null)
        {
            return Results.Unauthorized();
        }

        var userManager = httpContext.RequestServices.GetRequiredService<UserManager<ApplicationUser>>();
        var appUser = await CreateSubscriptionEndpoint.UserFromTokenAsync(userManager, httpContext.User);
        if (appUser is null)
        {
            return Results.Unauthorized();
        }

        var response = new MySubscriptionListResponse(request.CorrelationId());
        var subscriptions = await billing.GetSubscriptionsAsync(appUser.Id, httpContext.RequestAborted);

        foreach (var subscription in subscriptions)
        {
            response.Subscriptions.Add(CreateSubscriptionEndpoint.Map(subscription));
        }

        return Results.Ok(response);
    }
}

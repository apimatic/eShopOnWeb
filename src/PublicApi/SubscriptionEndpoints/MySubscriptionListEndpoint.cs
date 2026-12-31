using System.Linq;
using System.Threading.Tasks;
using AutoMapper;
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

/// <summary>
/// List the caller's own subscriptions
/// </summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, HttpContext>
{
    private readonly IMapper _mapper;

    public MySubscriptionListEndpoint(IMapper mapper)
    {
        _mapper = mapper;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext) =>
            {
                return await HandleAsync(httpContext);
            })
           .Produces<ListMySubscriptionsResponse>()
           .Produces(StatusCodes.Status503ServiceUnavailable)
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(HttpContext httpContext)
    {
        var userManager = httpContext.RequestServices.GetRequiredService<UserManager<ApplicationUser>>();
        var subscriber = await userManager.FindSubscriberAsync(httpContext.User);
        if (subscriber is null) return Results.Unauthorized();

        var subscriptionService = httpContext.RequestServices.GetRequiredService<ISubscriptionService>();
        var subscriptions = await subscriptionService.ListSubscriptionsAsync(subscriber, httpContext.RequestAborted);

        var response = new ListMySubscriptionsResponse();
        response.Subscriptions.AddRange(subscriptions.Select(_mapper.Map<SubscriptionDto>));

        return Results.Ok(response);
    }
}

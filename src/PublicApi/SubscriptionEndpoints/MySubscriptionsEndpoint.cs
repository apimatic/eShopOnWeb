using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// List subscriptions for the authenticated user's Maxio customer
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    private readonly IMaxioBillingService _billingService;

    public MySubscriptionsEndpoint(IMaxioBillingService billingService)
    {
        _billingService = billingService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext,
                UserManager<ApplicationUser> userManager,
                CancellationToken cancellationToken) =>
            {
                return await HandleAsync(httpContext, userManager, cancellationToken);
            })
            .Produces<MySubscriptionsResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        HttpContext httpContext,
        UserManager<ApplicationUser> userManager,
        CancellationToken cancellationToken = default)
    {
        var response = new MySubscriptionsResponse();

        try
        {
            var billingUser = await BillingUserResolver.ResolveAsync(httpContext.User, userManager);
            var subscriptions = await _billingService.GetMySubscriptionsAsync(
                billingUser.Reference,
                cancellationToken);

            response.Subscriptions.AddRange(subscriptions.Select(SubscriptionDto.FromModel));
            return Results.Ok(response);
        }
        catch (Exception ex) when (SubscriptionEndpointErrors.IsHandled(ex))
        {
            return SubscriptionEndpointErrors.Map(ex);
        }
    }
}

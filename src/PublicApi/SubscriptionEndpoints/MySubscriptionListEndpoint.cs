using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the subscriptions for the authenticated shopper, as reported by Maxio.</summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, MySubscriptionListRequest, HttpContext, ISubscriptionService>
{
    private readonly SubscriptionIdentityResolver _identityResolver;

    public MySubscriptionListEndpoint(SubscriptionIdentityResolver identityResolver)
    {
        _identityResolver = identityResolver;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext context, ISubscriptionService subscriptionService) =>
                await HandleAsync(new MySubscriptionListRequest(), context, subscriptionService))
            .Produces<MySubscriptionListResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        MySubscriptionListRequest request,
        HttpContext context,
        ISubscriptionService subscriptionService)
    {
        var response = new MySubscriptionListResponse(request.CorrelationId());

        var user = await _identityResolver.ResolveAsync(context.User);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            var subscriptions = await subscriptionService.GetSubscriptionsAsync(user);
            foreach (var subscription in subscriptions)
            {
                response.Subscriptions.Add(SubscriptionDto.From(subscription));
            }

            return Results.Ok(response);
        }
        catch (BillingUnavailableException ex)
        {
            return SubscriptionErrorResult.Create(StatusCodes.Status502BadGateway, ex.Message);
        }
    }
}

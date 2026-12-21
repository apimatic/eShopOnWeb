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

/// <summary>
/// List the authenticated user's subscriptions. Reads go to Maxio — the billing system of
/// record — so the list reflects current provider state and does not depend on the
/// app-local claim store. An empty list means the user has no Maxio customer yet.
/// </summary>
public class ListMySubscriptionsEndpoint : IEndpoint<IResult, ListMySubscriptionsRequest, IMaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (HttpContext httpContext, IMaxioSubscriptionService subscriptionService) =>
            {
                var userName = CurrentUser.GetName(httpContext.User);
                if (userName is null)
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(new ListMySubscriptionsRequest { UserName = userName }, subscriptionService);
            })
           .Produces<ListMySubscriptionsResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ListMySubscriptionsRequest request, IMaxioSubscriptionService subscriptionService)
    {
        var response = new ListMySubscriptionsResponse(request.CorrelationId());

        try
        {
            var subscriptions = await subscriptionService.GetMySubscriptionsAsync(request.UserName);
            response.Subscriptions.AddRange(SubscriptionDtoMapping.ToSubscriptionDtoList(subscriptions));
        }
        catch (MaxioSubscriptionException ex)
        {
            return SubscriptionErrorResults.From(ex);
        }

        return Results.Ok(response);
    }
}
using System;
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
/// Subscribe the authenticated user to a plan. The hero flow: ensures a Maxio customer
/// exists for the user (idempotent — a double click never creates two customers or two
/// subscriptions), enrolls them, and confirms plan/price/state/next-billing-date back.
/// </summary>
/// <remarks>
/// The caller's identity comes from the JWT only: the route assigns
/// <c>request.UserName</c> from the authenticated principal, discarding anything the body
/// carries. The plan handle is validated against the configured family's listing before any
/// write reaches Maxio. Returns 200 in every settlement case — including an idempotent
/// re-subscribe to a plan the user already holds, which returns the existing subscription.
/// </remarks>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, IMaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (HttpContext httpContext, CreateSubscriptionRequest request, IMaxioSubscriptionService subscriptionService) =>
            {
                var userName = CurrentUser.GetName(httpContext.User);
                if (userName is null)
                {
                    return Results.Unauthorized();
                }

                // Server-side identity assignment; any userName in the request body is discarded.
                request.UserName = userName;

                return await HandleAsync(request, subscriptionService);
            })
           .Produces<CreateSubscriptionResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, IMaxioSubscriptionService subscriptionService)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());

        try
        {
            var subscription = await subscriptionService.SubscribeAsync(request.UserName, request.PlanHandle);
            response.Subscription = SubscriptionDtoMapping.ToDto(subscription);
        }
        catch (SubscriptionPlanNotFoundException ex)
        {
            return SubscriptionErrorResults.NotFound(ex.Message);
        }
        catch (MaxioSubscriptionException ex)
        {
            return SubscriptionErrorResults.From(ex);
        }

        return Results.Ok(response);
    }
}
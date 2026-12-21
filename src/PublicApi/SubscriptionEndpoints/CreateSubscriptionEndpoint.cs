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

/// <summary>Subscribes the authenticated shopper to a plan, idempotently.</summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, HttpContext, ISubscriptionService>
{
    private readonly SubscriptionIdentityResolver _identityResolver;

    public CreateSubscriptionEndpoint(SubscriptionIdentityResolver identityResolver)
    {
        _identityResolver = identityResolver;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, HttpContext context, ISubscriptionService subscriptionService) =>
                await HandleAsync(request, context, subscriptionService))
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
        HttpContext context,
        ISubscriptionService subscriptionService)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());

        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return SubscriptionErrorResult.Create(StatusCodes.Status400BadRequest, "PlanHandle is required.");
        }

        var user = await _identityResolver.ResolveAsync(context.User);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            var result = await subscriptionService.SubscribeAsync(user, request.PlanHandle);
            response.Subscription = SubscriptionDto.From(result.Subscription);
            response.Created = result.Created;
            response.Message = result.Created
                ? "Subscription created in Maxio."
                : "Subscription already existed; returned the existing subscription.";

            return result.Created
                ? Results.Created("api/my-subscriptions", response)
                : Results.Ok(response);
        }
        catch (SubscriptionPlanNotFoundException ex)
        {
            return SubscriptionErrorResult.Create(StatusCodes.Status404NotFound, ex.Message);
        }
        catch (ActiveSubscriptionExistsException ex)
        {
            return SubscriptionErrorResult.Create(StatusCodes.Status409Conflict, ex.Message);
        }
        catch (BillingUnavailableException ex)
        {
            return SubscriptionErrorResult.Create(StatusCodes.Status502BadGateway, ex.Message);
        }
    }
}

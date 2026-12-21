using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to a plan. Repeating the same request
/// returns the existing subscription instead of creating another one.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, BillingCustomer, IMaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, HttpContext context, UserManager<ApplicationUser> userManager,
             IMaxioSubscriptionService subscriptionService) =>
            {
                var customer = await SubscriptionCustomerResolver.ResolveAsync(context, userManager);
                if (customer is null)
                {
                    return Results.Unauthorized();
                }

                if (string.IsNullOrWhiteSpace(request.PlanHandle))
                {
                    return Results.BadRequest("A planHandle is required.");
                }

                return await HandleAsync(request, customer, subscriptionService);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
        BillingCustomer customer,
        IMaxioSubscriptionService subscriptionService)
    {
        var result = await subscriptionService.SubscribeAsync(customer, request.PlanHandle!);
        var response = new CreateSubscriptionResponse(request.CorrelationId())
        {
            CreatedNew = result.CreatedNew,
            Subscription = UserSubscriptionDto.FromModel(result.Subscription)
        };

        return result.CreatedNew
            ? Results.Created("/api/my-subscriptions", response)
            : Results.Ok(response);
    }
}

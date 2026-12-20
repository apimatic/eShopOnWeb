using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models.SubscriptionBilling;
using Microsoft.eShopWeb.Infrastructure.SubscriptionBilling;
using MinimalApi.Endpoint;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to a plan.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, HttpContext, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreateSubscriptionRequest request, HttpContext context, ISubscriptionBillingService billingService) =>
                await HandleAsync(request, context, billingService))
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints")
            .WithMetadata(new SwaggerOperationAttribute
            {
                Summary = "Subscribes to a plan",
                Description = "Ensures a Maxio customer exists and enrolls them in the selected plan; safe to retry"
            });
    }

    public async Task<IResult> HandleAsync(
        CreateSubscriptionRequest request, HttpContext context, ISubscriptionBillingService billingService)
    {
        var owner = await SubscriptionEndpointHelpers.ResolveOwnerAsync(context);
        if (owner is null)
        {
            return Results.Unauthorized();
        }

        if (request is null || string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.BadRequest(new { error = "planHandle is required" });
        }

        var response = new CreateSubscriptionResponse(Guid.NewGuid());
        try
        {
            var details = await billingService.SubscribeAsync(
                new SubscribeRequest(owner, request.PlanHandle.Trim()), context.RequestAborted);
            response.Subscription = SubscriptionEndpointHelpers.ToDto(details);
            return Results.Created("api/my-subscriptions", response);
        }
        catch (MaxioApiException exception)
        {
            return SubscriptionEndpointHelpers.FromBillingException(exception);
        }
        catch (ArgumentException exception)
        {
            return Results.BadRequest(new { error = exception.Message });
        }
    }
}

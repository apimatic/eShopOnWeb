using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a plan. Safe to retry / double-click:
/// the same user + plan always resolves to the same Maxio subscription.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, HttpContext httpContext, ISubscriptionService subscriptions) =>
            {
                var identity = SubscriptionPresentation.IdentityFrom(httpContext);
                request.UserId = identity.UserId;
                request.Email = identity.Email;
                request.RequestAborted = httpContext.RequestAborted;
                return await HandleAsync(request, subscriptions);
            })
            .Produces<CreateSubscriptionResponse>()
            .ProducesValidationProblem()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionService subscriptions)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());

        try
        {
            if (string.IsNullOrWhiteSpace(request.PlanHandle))
            {
                return Results.BadRequest(new { error = "PlanHandle is required." });
            }

            var identity = SubscriptionPresentation.IdentityFrom(request);
            var result = await subscriptions.SubscribeAsync(
                identity.UserId, identity.Email, request.PlanHandle, request.RequestAborted);

            response.Subscription = SubscriptionPresentation.ToDto(result.Subscription);
            response.CreatedNow = result.CreatedNow;

            return result.CreatedNow
                ? Results.Created("/api/my-subscriptions", response)
                : Results.Ok(response);
        }
        catch (Exception exception)
        {
            return SubscriptionPresentation.FromException(exception);
        }
    }
}

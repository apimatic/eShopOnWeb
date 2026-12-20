using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Subscribes the authenticated shopper to a plan offered by Maxio.</summary>
public class CreateSubscriptionEndpoint(
    IHttpContextAccessor accessor,
    SubscriptionService subscriptions) : IEndpoint<IResult, CreateSubscriptionRequest, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, SubscriptionService service, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(request, service);
            })
            .Produces<CreateSubscriptionResponse>()
            .ProducesValidationProblem()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, SubscriptionService service)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());
        var userName = accessor.HttpContext?.User?.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
            return Results.Unauthorized();

        response.Subscription = await service.SubscribeAsync(
            userName, request.PlanHandle, accessor.HttpContext?.RequestAborted ?? CancellationToken.None);
        return Results.Created("api/my-subscriptions", response);
    }
}

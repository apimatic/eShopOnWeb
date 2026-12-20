using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Subscribes the authenticated user to a plan in the configured family.</summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext context, CreateSubscriptionRequest request, ISubscriptionService subscriptionService, CancellationToken cancellationToken) =>
            {
                // Identity comes from the bearer token, never from the request body.
                request.UserName = context.User.Identity?.Name;
                if (string.IsNullOrWhiteSpace(request.UserName))
                {
                    return Results.Unauthorized();
                }

                request.CancellationToken = cancellationToken;
                return await HandleAsync(request, subscriptionService);
            })
            .Produces<CreateSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints")
            .WithMetadata(new SwaggerOperationAttribute(
                "Subscribe to a plan",
                "Idempotently enrolls the authenticated user in a Maxio plan"));
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionService subscriptionService)
    {
        var result = await subscriptionService.SubscribeAsync(
            request.UserName!,
            request.PlanHandle ?? string.Empty,
            request.CancellationToken);

        var response = new CreateSubscriptionResponse(request.CorrelationId())
        {
            Subscription = result.Subscription,
            CreatedNow = result.CreatedNow
        };

        return Results.Ok(response);
    }
}

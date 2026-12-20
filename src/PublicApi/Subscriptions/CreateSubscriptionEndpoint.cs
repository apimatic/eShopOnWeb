using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Subscribes the authenticated user to a plan from the configured Maxio product family.
/// </summary>
public sealed class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request,
             HttpContext context,
             ISubscriptionIdentityResolver identity,
             ISubscriptionService service,
             CancellationToken ct) =>
            {
                var resolved = await identity.ResolveAsync(context.User, ct);
                request.UserKey = resolved.UserKey;
                request.Email = resolved.Email;
                request.CancellationToken = ct;
                return await HandleAsync(request, service);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .WithTags("Subscriptions");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionService service)
    {
        var subscription = await service.SubscribeAsync(
            request.UserKey, request.Email, request.PlanHandle, request.CancellationToken);
        var response = new CreateSubscriptionResponse(request.CorrelationId())
        {
            Subscription = subscription
        };
        return Results.Created("api/my-subscriptions", response);
    }
}

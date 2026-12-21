using System;
using System.Security.Claims;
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

/// <summary>Subscribes the authenticated shopper to a plan (idempotent).</summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest body, ClaimsPrincipal user, HttpContext context, ISubscriptionService service) =>
            {
                var identity = SubscriptionEndpointHelpers.TryGetIdentity(user);
                if (identity is null)
                {
                    return Results.Unauthorized();
                }

                var request = new CreateSubscriptionRequest(body.PlanHandle, identity, context.RequestAborted);
                return await HandleAsync(request, service);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces(StatusCodes.Status200OK)
            .WithTags("SubscriptionEndpoints")
            .WithMetadata(new SwaggerOperationAttribute
            {
                Summary = "Subscribe to a plan",
                Description = "Ensures a Maxio customer exists and subscribes them to the requested plan. Repeated calls return the existing subscription.",
                OperationId = "subscriptions.create",
                Tags = new[] { "SubscriptionEndpoints" }
            });
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionService service)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.BadRequest(new { Error = "planHandle is required." });
        }

        var result = await service.SubscribeAsync(request.Identity!, request.PlanHandle!, request.CancellationToken);
        var response = new CreateSubscriptionResponse(request.CorrelationId())
        {
            Subscription = result.Subscription
        };

        // A replay of a previous subscription is not a new resource.
        return result.Created
            ? Results.Created("api/my-subscriptions", response)
            : Results.Ok(response);
    }
}

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of a plan returned by GET /api/subscription-plans.</summary>
    public string? PlanHandle { get; init; }

    public SubscriptionIdentity? Identity { get; init; }
    public CancellationToken CancellationToken { get; }

    public CreateSubscriptionRequest()
    {
    }

    public CreateSubscriptionRequest(string? planHandle, SubscriptionIdentity identity, CancellationToken cancellationToken)
    {
        PlanHandle = planHandle;
        Identity = identity;
        CancellationToken = cancellationToken;
    }
}

public class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId)
    {
    }

    public CreateSubscriptionResponse()
    {
    }

    public SubscriptionDto Subscription { get; set; } = new();
}

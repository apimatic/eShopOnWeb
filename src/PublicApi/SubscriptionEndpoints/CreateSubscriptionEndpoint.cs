using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.SubscriptionBilling;
using MinimalApi.Endpoint;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to a plan from the configured catalog.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, SubscriptionOrchestrator>
{
    private readonly IHttpContextAccessor _accessor;

    public CreateSubscriptionEndpoint(IHttpContextAccessor accessor)
    {
        _accessor = accessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, SubscriptionOrchestrator subscriptions) =>
                await HandleAsync(request, subscriptions))
            .Produces<CreateSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints")
            .WithMetadata(new SwaggerOperationAttribute
            {
                Summary = "Subscribes the current user to a plan",
                Description = "Creates a Maxio customer and subscription; the user identity comes from the bearer token.",
                OperationId = "subscriptions.create"
            });
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, SubscriptionOrchestrator subscriptions)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            _accessor.HttpContext?.RequestAborted ?? CancellationToken.None);
        timeout.CancelAfter(TimeSpan.FromSeconds(35));
        var cancellationToken = timeout.Token;

        var response = new CreateSubscriptionResponse(request.CorrelationId());
        var user = _accessor.HttpContext?.User ?? new ClaimsPrincipal();

        // The bearer token is the only source of identity; the body never
        // carries a user id, customer reference or payment credential.
        var userKey = user.Identity?.Name ?? user.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userKey))
        {
            return Results.Unauthorized();
        }

        var email = user.FindFirstValue(ClaimTypes.Email) ?? userKey;
        var confirmation = await subscriptions.SubscribeAsync(
            userKey,
            email,
            request.PlanHandle,
            cancellationToken);

        response.Subscription = confirmation;
        return Results.Ok(response);
    }
}

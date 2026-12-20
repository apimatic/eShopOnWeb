using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Enrolls the authenticated user in a Maxio subscription plan. Repeated calls for the
/// same user and plan return the existing subscription instead of creating a duplicate.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionService, IHttpContextAccessor>
{
    private readonly ILogger<CreateSubscriptionEndpoint> _logger;

    public CreateSubscriptionEndpoint(ILogger<CreateSubscriptionEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreateSubscriptionRequest request,
                   ISubscriptionService subscriptionService,
                   IHttpContextAccessor accessor) =>
            {
                return await HandleAsync(request, subscriptionService, accessor);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints")
            .WithMetadata(new SwaggerOperationAttribute
            {
                Summary = "Subscribe to a plan",
                Description = "Creates (or returns the existing) Maxio subscription for the authenticated user.",
                Tags = ["SubscriptionEndpoints"]
            });
    }

    public async Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
        ISubscriptionService service,
        IHttpContextAccessor accessor)
    {
        var context = accessor.HttpContext;
        if (context is null)
        {
            return Results.Unauthorized();
        }

        var userName = SubscriptionIdentity.GetUserName(context.User);
        if (userName is null)
        {
            return Results.Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.BadRequest(new { CorrelationId = request.CorrelationId(), Message = "PlanHandle is required." });
        }

        try
        {
            var subscription = await service.SubscribeAsync(
                userName,
                request.PlanHandle.Trim(),
                context.RequestAborted);
            var response = new CreateSubscriptionResponse(request.CorrelationId())
            {
                Subscription = subscription
            };
            return Results.Ok(response);
        }
        catch (SubscriptionPlanNotFoundException ex)
        {
            return Results.NotFound(new { CorrelationId = request.CorrelationId(), ex.Message });
        }
        catch (MaxioApiException ex)
        {
            _logger.LogError(ex, "Maxio subscription request failed (correlation {CorrelationId}).", request.CorrelationId());
            return Results.Json(
                new { CorrelationId = request.CorrelationId(), Message = "The billing provider could not complete the request." },
                statusCode: StatusCodes.Status502BadGateway);
        }
    }
}

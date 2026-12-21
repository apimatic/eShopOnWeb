using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Subscribes the authenticated shopper to a plan. Repeated submissions are idempotent:
/// the same plan never creates a second Maxio subscription.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CreateSubscriptionEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ISubscriptionBillingService billingService) =>
            {
                return await HandleAsync(request, billingService);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .WithTags("SubscriptionEndpoints")
            .WithMetadata(new SwaggerOperationAttribute
                {
                    Summary = "Subscribe to a plan",
                    Description = "Ensures a Maxio customer for the signed-in user, enrolls them in the chosen plan and returns plan, price, state and next billing date. Idempotent by user and plan.",
                    OperationId = "subscriptions.create",
                    Tags = new[] { "SubscriptionEndpoints" }
                });
    }

    public async Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
        ISubscriptionBillingService billingService)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());
        var httpContext = _httpContextAccessor.HttpContext;
        var userName = httpContext?.User?.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
            return Results.Unauthorized();

        if (string.IsNullOrWhiteSpace(request.PlanHandle))
            return Error(StatusCodes.Status400BadRequest, "PlanHandle is required.", response.CorrelationId());

        var cancellationToken = httpContext?.RequestAborted ?? System.Threading.CancellationToken.None;

        try
        {
            var outcome = await billingService.SubscribeAsync(userName, request.PlanHandle, cancellationToken);
            response.Subscription = outcome.Subscription;

            return outcome.Created
                ? Results.Created("/api/my-subscriptions", response)
                : Results.Ok(response);
        }
        catch (SubscriptionPlanNotFoundException exception)
        {
            return Error(StatusCodes.Status404NotFound, exception.Message, response.CorrelationId());
        }
        catch (MaxioApiException exception)
        {
            var statusCode = exception.IsConflict
                ? StatusCodes.Status409Conflict
                : (int)exception.StatusCode >= 500 || (int)exception.StatusCode == 429
                    ? StatusCodes.Status502BadGateway
                    : StatusCodes.Status400BadRequest;

            return Error(statusCode, "The billing provider rejected the subscription request.", response.CorrelationId(), exception.Errors);
        }
    }

    private static IResult Error(int statusCode, string message, Guid correlationId, System.Collections.Generic.IReadOnlyList<string>? details = null)
    {
        return Results.Json(
            new
            {
                error = message,
                details,
                correlationId
            },
            statusCode: statusCode);
    }
}

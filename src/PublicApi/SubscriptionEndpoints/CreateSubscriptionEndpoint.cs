using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the calling user to a plan. Idempotent per user and product family: repeating the request returns
/// the existing subscription (200) instead of creating another one (201).
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionEndpoint.Command, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, HttpContext httpContext, ISubscriptionBillingService billing) =>
            {
                return await HandleAsync(new Command(request, httpContext), billing);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces<ProblemDetails>(StatusCodes.Status400BadRequest)
            .Produces<ProblemDetails>(StatusCodes.Status409Conflict)
            .Produces<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)
            .Produces<ProblemDetails>(StatusCodes.Status502BadGateway)
            .Produces<ProblemDetails>(StatusCodes.Status504GatewayTimeout)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(Command command, ISubscriptionBillingService billing)
    {
        var response = new CreateSubscriptionResponse(command.Request.CorrelationId());

        // Identity comes from the validated token only, never from the request body.
        var userName = command.HttpContext.User.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(userName))
            return Results.Unauthorized();

        try
        {
            var result = await billing.SubscribeAsync(userName, command.Request.PlanHandle ?? string.Empty);
            response.Subscription = SubscriptionDto.From(result.Subscription);
            response.Created = result.Created;
            return result.Created
                ? Results.Created("api/my-subscriptions", response)
                : Results.Ok(response);
        }
        catch (BillingException ex)
        {
            return BillingProblem.From(ex, command.HttpContext);
        }
    }

    public sealed record Command(CreateSubscriptionRequest Request, HttpContext HttpContext);
}

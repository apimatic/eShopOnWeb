using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Subscribes the authenticated shopper to a plan. Idempotent: repeated submissions
/// return the existing subscription instead of creating a second one.
/// </summary>
public class SubscriptionCreateEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, HttpContext>
{
    private readonly ISubscriptionService _subscriptionService;
    private readonly ILogger<SubscriptionCreateEndpoint> _logger;

    public SubscriptionCreateEndpoint(ISubscriptionService subscriptionService, ILogger<SubscriptionCreateEndpoint> logger)
    {
        _subscriptionService = subscriptionService;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            [SwaggerOperation(
                Summary = "Subscribes the current shopper to a plan",
                Description = "Ensures a Maxio customer exists and enrolls the shopper in the requested plan.",
                OperationId = "subscriptions.create",
                Tags = new[] { "SubscriptionEndpoints" })]
            async (CreateSubscriptionRequest request, HttpContext context) =>
                await HandleAsync(request, context))
            .Produces<CreateSubscriptionResponse>()
            .ProducesValidationProblem()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, HttpContext context)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());

        try
        {
            var result = await _subscriptionService.SubscribeAsync(context.User, request.PlanHandle, context.RequestAborted);
            response.Subscription = result.Subscription;
            response.Created = result.Created;
        }
        catch (Exception ex)
        {
            return SubscriptionErrorResult.Create(ex, _logger, request.CorrelationId());
        }

        return Results.Ok(response);
    }
}

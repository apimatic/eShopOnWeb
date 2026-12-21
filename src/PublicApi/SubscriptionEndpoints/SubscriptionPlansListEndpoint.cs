using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the subscription plans available in the configured Maxio product family.</summary>
public class SubscriptionPlansListEndpoint : IEndpoint<IResult, HttpContext>
{
    private readonly ISubscriptionService _subscriptionService;

    public SubscriptionPlansListEndpoint(ISubscriptionService subscriptionService)
    {
        _subscriptionService = subscriptionService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext context, CancellationToken cancellationToken) =>
                await HandleAsync(cancellationToken))
            .Produces<ListSubscriptionPlansResponse>()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .WithMetadata(new SwaggerOperationAttribute
            {
                Summary = "List subscription plans",
                Description = "Lists subscribable plans from the configured Maxio product family.",
                Tags = new[] { "SubscriptionEndpoints" }
            })
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(HttpContext context) => HandleAsync(context.RequestAborted);

    private async Task<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        try
        {
            var plans = await _subscriptionService.GetPlansAsync(cancellationToken);
            return Results.Ok(new ListSubscriptionPlansResponse(Guid.NewGuid()) { Plans = plans });
        }
        catch (Exception ex) when (ex is SubscriptionPlanNotFoundException or MaxioCatalogException or MaxioApiException or ArgumentException)
        {
            return SubscriptionEndpointErrors.FromException(ex);
        }
    }
}

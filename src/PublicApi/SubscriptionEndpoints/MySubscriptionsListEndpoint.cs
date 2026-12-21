using System;
using System.Security.Claims;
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

/// <summary>Lists the authenticated user's subscriptions as reflected in Maxio.</summary>
public class MySubscriptionsListEndpoint : IEndpoint<IResult, HttpContext>
{
    private readonly ISubscriptionService _subscriptionService;

    public MySubscriptionsListEndpoint(ISubscriptionService subscriptionService)
    {
        _subscriptionService = subscriptionService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext context, CancellationToken cancellationToken) =>
                await HandleAsync(context, cancellationToken))
            .Produces<ListMySubscriptionsResponse>()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .WithMetadata(new SwaggerOperationAttribute
            {
                Summary = "List my subscriptions",
                Description = "Lists the subscriptions held by the authenticated eShopOnWeb user in Maxio.",
                Tags = new[] { "SubscriptionEndpoints" }
            })
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(HttpContext context) => HandleAsync(context, context.RequestAborted);

    private async Task<IResult> HandleAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var userName = context.User.FindFirstValue(ClaimTypes.Name) ?? context.User.FindFirstValue("sub");
        try
        {
            if (string.IsNullOrWhiteSpace(userName))
            {
                return Results.Problem(title: "Unauthorized", detail: "No authenticated user was found.",
                    statusCode: StatusCodes.Status401Unauthorized);
            }

            var subscriptions = await _subscriptionService.GetMySubscriptionsAsync(userName, cancellationToken);
            return Results.Ok(new ListMySubscriptionsResponse(Guid.NewGuid()) { Subscriptions = subscriptions });
        }
        catch (Exception ex) when (ex is MaxioCatalogException or MaxioApiException or ArgumentException)
        {
            return SubscriptionEndpointErrors.FromException(ex);
        }
    }
}

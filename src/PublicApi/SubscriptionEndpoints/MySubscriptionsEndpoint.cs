using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, SubscriptionBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public MySubscriptionsEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions", async (SubscriptionBillingService billing) =>
                await HandleAsync(billing))
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<System.Collections.Generic.IReadOnlyList<SubscriptionDto>>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionBillingService billing)
    {
        try
        {
            var context = _httpContextAccessor.HttpContext;
            if (context is null)
            {
                return Results.Problem(statusCode: StatusCodes.Status500InternalServerError, title: "Request context unavailable");
            }

            return Results.Ok(await billing.GetMySubscriptionsAsync(context.User, context.RequestAborted));
        }
        catch (SubscriptionBillingException ex)
        {
            return Results.Problem(statusCode: ex.StatusCode, title: ex.Title, detail: ex.Detail);
        }
        catch (OperationCanceledException) when (_httpContextAccessor.HttpContext?.RequestAborted.IsCancellationRequested != true)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status504GatewayTimeout,
                title: "Billing request timed out",
                detail: "The subscription lookup did not complete within the request time limit.");
        }
    }
}

using System;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the plans offered from the configured Maxio product family.</summary>
public class SubscriptionPlanListEndpoint : IEndpoint<IResult>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext context, IMaxioSubscriptionService service) =>
            {
                var correlationId = Guid.NewGuid();
                try
                {
                    var plans = await service.GetPlansAsync(correlationId, context.RequestAborted);
                    return Results.Ok(new ListSubscriptionPlansResponse(correlationId)
                    {
                        Plans = plans.Plans,
                        Truncated = plans.Truncated
                    });
                }
                catch (MaxioSubscriptionException ex)
                {
                    return SubscriptionEndpointErrors.ToResult(ex);
                }
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync() => Task.FromResult(Results.NotFound());
}

internal static class SubscriptionEndpointErrors
{
    public static IResult ToResult(MaxioSubscriptionException exception) =>
        Results.Json(
            new ErrorDetails
            {
                StatusCode = exception.ResponseStatus,
                Message = exception.Message
            },
            statusCode: exception.ResponseStatus);
}

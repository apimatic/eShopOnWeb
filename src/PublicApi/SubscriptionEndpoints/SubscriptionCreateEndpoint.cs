using System;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to a plan (idempotent per user and plan).
/// </summary>
public class SubscriptionCreateEndpoint : IEndpoint<IResult, SubscribeRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, ISubscriptionService subscriptionService, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(request, user, subscriptionService, cancellationToken);
            })
            .Produces<SubscribeResponse>(201)
            .Produces(400)
            .Produces(401)
            .Produces(404)
            .Produces(409)
            .Produces(422)
            .Produces(502)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscribeRequest request, ISubscriptionService subscriptionService) =>
        HandleAsync(request, new ClaimsPrincipal(), subscriptionService, CancellationToken.None);

    public async Task<IResult> HandleAsync(SubscribeRequest request, ClaimsPrincipal user, ISubscriptionService subscriptionService, CancellationToken cancellationToken)
    {
        var correlationId = Guid.NewGuid();

        try
        {
            var response = await subscriptionService.SubscribeAsync(user, request?.ProductHandle ?? string.Empty, correlationId, cancellationToken);
            return response.CreatedNewSubscription
                ? Results.Created("/api/my-subscriptions", response)
                : Results.Ok(response);
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
        catch (UnauthorizedAccessException)
        {
            return Results.Unauthorized();
        }
        catch (SubscriptionPlanNotFoundException ex)
        {
            return Results.NotFound(new { error = ex.Message });
        }
        catch (PaymentMethodRequiredException ex)
        {
            return Results.Json(new { error = ex.Message }, statusCode: 422);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            return Results.Json(new { error = ex.Message }, statusCode: 409);
        }
        catch (MaxioApiException ex)
        {
            return Results.Json(new { error = ex.Message }, statusCode: 502);
        }
    }
}

using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscribeEndpoint : IEndpoint<IResult, HttpContext, SubscribeToPlanRequest, IMaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", async (HttpContext context, SubscribeToPlanRequest request, IMaxioBillingService billingService) => await HandleAsync(context, request, billingService))
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<SubscribeResponse>(StatusCodes.Status200OK)
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .ProducesValidationProblem(StatusCodes.Status400BadRequest)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(HttpContext context, SubscribeToPlanRequest request, IMaxioBillingService billingService)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.ProductHandle)] = new[] { "A productHandle is required." } });
        }

        var user = await MySubscriptionsEndpoint.ResolveUserAsync(context);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            var result = await billingService.SubscribeAsync(user, request.ProductHandle, context.RequestAborted);
            return result.Created ? Results.Created("/api/my-subscriptions", result) : Results.Ok(result);
        }
        catch (ArgumentException)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.ProductHandle)] = new[] { "The selected plan is not available." } });
        }
        catch (MaxioApiError)
        {
            return Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: "The subscription billing service could not complete the request.");
        }
        catch (HttpRequestException)
        {
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "The subscription billing service is unavailable.");
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "The subscription billing service timed out.");
        }
    }
}

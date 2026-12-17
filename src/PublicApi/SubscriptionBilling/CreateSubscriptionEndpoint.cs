using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

public class CreateSubscriptionEndpoint : IEndpoint
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, System.Security.Claims.ClaimsPrincipal user, UserManager<ApplicationUser> userManager, ISubscriptionBillingService billingService, ILogger<CreateSubscriptionEndpoint> logger) =>
            {
                return await HandleAsync(httpContext, user, userManager, billingService, logger, httpContext.RequestAborted);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status409Conflict)
            .WithTags("SubscriptionBilling");
    }

    private static async Task<IResult> HandleAsync(
        HttpContext httpContext,
        System.Security.Claims.ClaimsPrincipal user,
        UserManager<ApplicationUser> userManager,
        ISubscriptionBillingService billingService,
        ILogger<CreateSubscriptionEndpoint> logger,
        CancellationToken cancellationToken)
    {
        var correlationId = Guid.NewGuid();
        CreateSubscriptionRequest? request;
        try
        {
            request = await ReadRequestAsync(httpContext.Request, cancellationToken);
        }
        catch (JsonException)
        {
            return Results.Json(
                new ErrorDetails { StatusCode = StatusCodes.Status400BadRequest, Message = "The request body is not valid JSON." },
                statusCode: StatusCodes.Status400BadRequest);
        }

        if (request is not null)
        {
            correlationId = request.CorrelationId();
        }

        var appUser = await SubscriptionEndpointHelpers.ResolveUserAsync(user, userManager);
        if (appUser is null)
        {
            return SubscriptionEndpointHelpers.UnauthorizedUser(correlationId);
        }

        try
        {
            var result = await billingService.SubscribeAsync(
                appUser.Id,
                appUser.UserName ?? appUser.Email ?? string.Empty,
                appUser.Email,
                request?.PlanHandle,
                correlationId,
                cancellationToken);

            var response = new CreateSubscriptionResponse(correlationId)
            {
                Subscription = MapSubscription(result.Subscription),
                AlreadySubscribed = result.AlreadySubscribed
            };

            return result.AlreadySubscribed
                ? Results.Ok(response)
                : Results.Created($"/api/subscriptions/{response.Subscription.Id}", response);
        }
        catch (SubscriptionBillingException ex)
        {
            return SubscriptionEndpointHelpers.Error(ex, correlationId, logger);
        }
    }

    private static async Task<CreateSubscriptionRequest?> ReadRequestAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(request.Body);
        var body = await reader.ReadToEndAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(body))
        {
            return new CreateSubscriptionRequest();
        }

        return JsonSerializer.Deserialize<CreateSubscriptionRequest>(body, JsonOptions) ?? new CreateSubscriptionRequest();
    }

    private static SubscriptionDto MapSubscription(SubscriptionDetails details)
    {
        return new SubscriptionDto
        {
            Id = details.Id,
            PlanHandle = details.PlanHandle,
            PlanName = details.PlanName,
            PriceInCents = details.PriceInCents,
            Price = details.Price,
            State = details.State,
            NextBillingAt = details.NextBillingAt
        };
    }
}

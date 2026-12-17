using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public class SubscribeEndpoint : IEndpoint
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
                async (HttpContext httpContext, ISubscriptionBillingService service, ICallerIdentityResolver identityResolver, CancellationToken cancellationToken) =>
                    await HandleAsync(httpContext, service, identityResolver, cancellationToken))
            .RequireAuthorization()
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .Produces<SubscribeResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        HttpContext httpContext,
        ISubscriptionBillingService service,
        ICallerIdentityResolver identityResolver,
        CancellationToken cancellationToken = default)
    {
        var correlationId = Guid.NewGuid();
        var caller = await identityResolver.ResolveAsync(httpContext.User, cancellationToken);
        if (caller is null)
        {
            return Results.Unauthorized();
        }

        SubscribeRequest? request = null;
        using (var reader = new StreamReader(httpContext.Request.Body))
        {
            var body = await reader.ReadToEndAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(body))
            {
                try
                {
                    request = JsonSerializer.Deserialize<SubscribeRequest>(body, JsonOptions);
                }
                catch (JsonException)
                {
                    return Results.Json(
                        new SubscriptionErrorResponse
                        {
                            StatusCode = StatusCodes.Status400BadRequest,
                            Message = "The request body is not valid JSON.",
                            CorrelationId = correlationId,
                            Code = SubscriptionFailureKind.Validation.ToString()
                        },
                        statusCode: StatusCodes.Status400BadRequest);
                }
            }
        }

        try
        {
            var outcome = await service.SubscribeAsync(caller, request?.PlanHandle, cancellationToken);
            var response = new SubscribeResponse(correlationId)
            {
                Created = outcome.Created,
                Customer = outcome.Customer,
                Subscription = outcome.Subscription
            };

            return outcome.Created
                ? Results.Created("/api/my-subscriptions", response)
                : Results.Ok(response);
        }
        catch (SubscriptionBillingException exception)
        {
            return SubscriptionEndpointResults.FromException(exception, correlationId);
        }
    }
}

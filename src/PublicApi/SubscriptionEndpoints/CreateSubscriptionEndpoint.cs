using System;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, IMaxioBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILogger<CreateSubscriptionEndpoint> _logger;

    public CreateSubscriptionEndpoint(
        IHttpContextAccessor httpContextAccessor,
        ILogger<CreateSubscriptionEndpoint> logger)
    {
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            async (CreateSubscriptionRequest request, IMaxioBillingService billingService, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(request, billingService, cancellationToken);
            })
            .RequireAuthorization()
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<ErrorDetails>(StatusCodes.Status400BadRequest)
            .Produces<ErrorDetails>(StatusCodes.Status404NotFound)
            .Produces<ErrorDetails>(StatusCodes.Status422UnprocessableEntity)
            .Produces<ErrorDetails>(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(CreateSubscriptionRequest request, IMaxioBillingService billingService)
    {
        return HandleAsync(request, billingService, CancellationToken.None);
    }

    public async Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
        IMaxioBillingService billingService,
        CancellationToken cancellationToken)
    {
        if (!SubscriptionEndpointResults.TryGetCaller(_httpContextAccessor.HttpContext, out var caller, out var errorResult))
        {
            return errorResult!;
        }

        var planHandle = request.GetRequestedPlanHandle();
        if (planHandle is null)
        {
            return Results.BadRequest(new ErrorDetails
            {
                StatusCode = StatusCodes.Status400BadRequest,
                Message = "planHandle is required."
            });
        }

        try
        {
            var result = await billingService.SubscribeAsync(
                caller!.Reference,
                caller.Email,
                planHandle,
                cancellationToken);

            var response = new CreateSubscriptionResponse(request.CorrelationId())
            {
                Created = result.Created,
                Subscription = SubscriptionDtoMapper.ToDto(result.Subscription)
            };

            return result.Created
                ? Results.Created("/api/my-subscriptions", response)
                : Results.Ok(response);
        }
        catch (Exception exception) when (exception is MaxioApiException or SubscriptionPlanNotFoundException or SubscriptionValidationException)
        {
            return SubscriptionEndpointResults.ToErrorResult(exception, _logger);
        }
    }
}

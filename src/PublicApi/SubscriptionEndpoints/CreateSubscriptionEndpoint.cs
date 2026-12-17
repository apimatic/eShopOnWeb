using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribe the authenticated user to a Maxio plan (idempotent)
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint
{
    private readonly IMaxioBillingService _billingService;

    public CreateSubscriptionEndpoint(IMaxioBillingService billingService)
    {
        _billingService = billingService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request,
                HttpContext httpContext,
                UserManager<ApplicationUser> userManager,
                CancellationToken cancellationToken) =>
            {
                return await HandleAsync(request, httpContext, userManager, cancellationToken);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
        HttpContext httpContext,
        UserManager<ApplicationUser> userManager,
        CancellationToken cancellationToken = default)
    {
        var productHandle = request.ResolveProductHandle();
        var productId = request.ResolveProductId();

        if (string.IsNullOrWhiteSpace(productHandle) && !productId.HasValue)
        {
            return Results.BadRequest(new { error = "A product handle is required." });
        }

        try
        {
            var billingUser = await BillingUserResolver.ResolveAsync(httpContext.User, userManager);
            var result = await _billingService.SubscribeAsync(
                billingUser,
                productHandle,
                productId,
                cancellationToken);

            var response = new CreateSubscriptionResponse(request.CorrelationId())
            {
                Subscription = SubscriptionDto.FromModel(result.Subscription),
                Created = result.Created
            };

            return result.Created
                ? Results.Created($"api/subscriptions/{result.Subscription.Id}", response)
                : Results.Ok(response);
        }
        catch (Exception ex) when (SubscriptionEndpointErrors.IsHandled(ex))
        {
            return SubscriptionEndpointErrors.Map(ex);
        }
    }
}

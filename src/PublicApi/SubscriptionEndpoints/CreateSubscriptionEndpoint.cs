using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Services;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Enrolls the authenticated user in a plan, idempotently.</summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, IMaxioBillingService>
{
    private readonly UserManager<ApplicationUser> _userManager;

    public CreateSubscriptionEndpoint(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ClaimsPrincipal user, CreateSubscriptionRequest request, IMaxioBillingService billing,
                HttpContext httpContext) =>
                await HandleAsync(user, request, billing, httpContext.RequestAborted))
            .Produces<CreateSubscriptionResponse>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status502BadGateway)
            .Produces(StatusCodes.Status503ServiceUnavailable)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(CreateSubscriptionRequest request, IMaxioBillingService billing) =>
        HandleAsync(new ClaimsPrincipal(), request, billing, CancellationToken.None);

    public async Task<IResult> HandleAsync(
        ClaimsPrincipal principal, CreateSubscriptionRequest request, IMaxioBillingService billing,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            throw new MaxioBillingException(
                MaxioBillingFailure.Validation, StatusCodes.Status400BadRequest, "A planHandle is required.");
        }

        var (userId, email) = await SubscriptionUser.ResolveAsync(principal, _userManager).ConfigureAwait(false);
        var subscription = await billing
            .SubscribeAsync(userId, request.PlanHandle.Trim(), email, cancellationToken)
            .ConfigureAwait(false);

        var response = new CreateSubscriptionResponse(request.CorrelationId()) { Subscription = subscription };
        return Results.Ok(response);
    }
}

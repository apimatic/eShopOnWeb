using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AutoMapper;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the current user to a plan
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (
                SubscribeRequest request,
                ISubscriptionService subscriptionService,
                IMapper mapper,
                UserManager<ApplicationUser> userManager,
                IHttpContextAccessor httpContextAccessor,
                CancellationToken cancellationToken) =>
                await HandleAsync(request, subscriptionService, mapper, userManager, httpContextAccessor, cancellationToken))
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status422UnprocessableEntity)
            .WithTags("SubscriptionEndpoints");
    }

    private static async Task<IResult> HandleAsync(
        SubscribeRequest request,
        ISubscriptionService subscriptionService,
        IMapper mapper,
        UserManager<ApplicationUser> userManager,
        IHttpContextAccessor httpContextAccessor,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.BadRequest(new { statusCode = StatusCodes.Status400BadRequest, message = "PlanHandle is required." });
        }

        var userName = httpContextAccessor.HttpContext?.User.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return Results.Unauthorized();
        }

        var applicationUser = await userManager.FindByNameAsync(userName);
        if (applicationUser is null)
        {
            return Results.Unauthorized();
        }

        var email = !string.IsNullOrWhiteSpace(applicationUser.Email)
            ? applicationUser.Email!
            : applicationUser.UserName ?? userName;
        var customerReference = BillingReferences.ForCustomer(applicationUser.UserName ?? userName);
        var (firstName, lastName) = SplitName(email);
        var customer = new BillingCustomer(customerReference, email, firstName, lastName);

        var subscription = await subscriptionService.SubscribeAsync(customer, request.PlanHandle, cancellationToken);
        var response = new SubscribeResponse(request.CorrelationId())
        {
            Subscription = mapper.Map<SubscriptionDto>(subscription)
        };

        return Results.Created("api/my-subscriptions", response);
    }

    private static (string FirstName, string LastName) SplitName(string email)
    {
        var localPart = email.Split('@')[0];
        var parts = localPart.Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length switch
        {
            0 => ("eShop", "Customer"),
            1 => (parts[0], "Customer"),
            _ => (parts[0], parts[1])
        };
    }
}

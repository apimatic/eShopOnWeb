using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (
                CreateSubscriptionRequest request,
                ClaimsPrincipal principal,
                UserManager<ApplicationUser> userManager,
                ISubscriptionBillingService billingService,
                CancellationToken cancellationToken) =>
            {
                var caller = await BillingUserResolver.ResolveAsync(principal, userManager);
                return await HandleAsync(request, billingService, caller, cancellationToken);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status422UnprocessableEntity)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionBillingService billingService)
    {
        return HandleAsync(request, billingService, null, CancellationToken.None);
    }

    private async Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
        ISubscriptionBillingService billingService,
        BillingCustomerIdentity? caller,
        CancellationToken cancellationToken)
    {
        if (caller is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            var outcome = await billingService.SubscribeAsync(
                caller,
                request.ResolvePlanHandle(),
                request.ResolvePlanId(),
                cancellationToken);

            var subscriptionDto = MapSubscription(outcome.Subscription);
            var response = new CreateSubscriptionResponse(request.CorrelationId())
            {
                Subscription = subscriptionDto,
                Created = outcome.Created,
                SubscriptionId = subscriptionDto.Id,
                PlanHandle = subscriptionDto.PlanHandle,
                PlanName = subscriptionDto.PlanName,
                PriceInCents = subscriptionDto.PriceInCents,
                Price = subscriptionDto.Price,
                State = subscriptionDto.State,
                NextBillingDate = subscriptionDto.NextBillingDate
            };

            if (outcome.Created)
            {
                return Results.Created($"api/my-subscriptions/{subscriptionDto.Id}", response);
            }

            return Results.Ok(response);
        }
        catch (SubscriptionBillingException exception)
        {
            return Results.Json(new { error = exception.Message, code = exception.Code }, statusCode: exception.StatusCode);
        }
        catch (MaxioApiException exception)
        {
            return Results.Json(new { error = exception.Message, code = "maxio_error" }, statusCode: 502);
        }
    }

    private static SubscriptionDto MapSubscription(SubscriptionDetails subscription)
    {
        return new SubscriptionDto
        {
            Id = subscription.Id,
            Reference = subscription.Reference,
            State = subscription.State,
            ProductId = subscription.ProductId,
            PlanHandle = subscription.PlanHandle,
            PlanName = subscription.PlanName,
            PlanDescription = subscription.PlanDescription,
            PriceInCents = subscription.PriceInCents,
            Price = subscription.Price,
            Interval = subscription.Interval,
            IntervalUnit = subscription.IntervalUnit,
            NextBillingDate = subscription.NextBillingDate,
            NextAssessmentAt = subscription.NextAssessmentAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CreatedAt = subscription.CreatedAt,
            UpdatedAt = subscription.UpdatedAt,
            CustomerId = subscription.CustomerId,
            CustomerReference = subscription.CustomerReference,
            PaymentCollectionMethod = subscription.PaymentCollectionMethod
        };
    }
}


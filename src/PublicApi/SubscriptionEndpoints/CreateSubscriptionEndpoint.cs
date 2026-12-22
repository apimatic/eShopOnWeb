using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a plan (idempotently): ensures a Maxio
/// customer exists for the user, enrolls them onto the plan, and returns the
/// resulting subscription (plan, price, state, next billing date).
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionEnrollmentRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request,
             HttpContext httpContext,
             UserManager<ApplicationUser> userManager,
             ISubscriptionBillingService subscriptionBillingService) =>
            {
                var caller = await SubscriptionCaller.ResolveAsync(httpContext, userManager);
                if (caller is null)
                {
                    return Results.Unauthorized();
                }

                var enrollmentRequest = new CreateSubscriptionEnrollmentRequest(
                    request?.PlanHandle,
                    caller.Reference,
                    caller.Email,
                    caller.FirstName,
                    caller.LastName);

                return await HandleAsync(enrollmentRequest, subscriptionBillingService);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionEnrollmentRequest request, ISubscriptionBillingService subscriptionBillingService)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.BadRequest(new BlazorShared.Models.ErrorDetails
            {
                StatusCode = StatusCodes.Status400BadRequest,
                Message = "A plan handle is required. Browse available plans at GET /api/subscription-plans."
            });
        }

        var response = new CreateSubscriptionResponse(request.CorrelationId());

        try
        {
            var enrollment = await subscriptionBillingService.EnrollAsync(new ApplicationCore.SubscriptionBilling.SubscriptionEnrollmentRequest
            {
                CustomerReference = request.CustomerReference,
                CustomerEmail = request.CustomerEmail,
                CustomerFirstName = request.CustomerFirstName,
                CustomerLastName = request.CustomerLastName,
                PlanHandle = request.PlanHandle.Trim()
            });

            response.Subscription = new SubscriptionDto
            {
                Id = enrollment.Subscription.Id,
                State = enrollment.Subscription.State,
                PlanHandle = enrollment.Subscription.PlanHandle,
                PlanName = enrollment.Subscription.PlanName,
                PriceInCents = enrollment.Subscription.PriceInCents,
                Interval = enrollment.Subscription.Interval,
                IntervalUnit = enrollment.Subscription.IntervalUnit,
                CurrentPeriodStartedAt = enrollment.Subscription.CurrentPeriodStartedAt,
                CurrentPeriodEndsAt = enrollment.Subscription.CurrentPeriodEndsAt,
                NextAssessmentAt = enrollment.Subscription.NextAssessmentAt,
                CreatedAt = enrollment.Subscription.CreatedAt,
                ActivatedAt = enrollment.Subscription.ActivatedAt
            };

            response.Customer = new SubscriptionCustomerDto
            {
                Id = enrollment.Customer.Id,
                Reference = enrollment.Customer.Reference,
                Email = enrollment.Customer.Email
            };

            response.Created = enrollment.Created;

            return enrollment.Created
                ? Results.Created($"/api/my-subscriptions/{response.Subscription.Id}", response)
                : Results.Ok(response);
        }
        catch (MaxioApiException ex)
        {
            return SubscriptionErrorResults.FromMaxioException(ex);
        }
    }
}
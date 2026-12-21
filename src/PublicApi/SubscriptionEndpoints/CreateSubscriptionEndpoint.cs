using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Services.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated caller to a plan. Ensures a Maxio customer exists for the
/// caller and enrolls them; idempotent — an existing live subscription to the same plan is
/// returned instead of creating a duplicate.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, IMaxioBillingClient>
{
    /// <summary>
    /// Subscription states considered "live" for idempotency: a subscription in any of these
    /// states already enrolls the customer, so subscribing again is a no-op.
    /// </summary>
    private static readonly HashSet<string> LiveStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "pending", "trialing", "assessing", "active", "past_due", "paused"
    };

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreateSubscriptionRequest request, ClaimsPrincipal user,
                UserManager<ApplicationUser> userManager, IMaxioBillingClient billingClient) =>
            {
                // Overwrite any client-supplied identity values with the authenticated caller's.
                var profile = await SubscriptionUserResolver.ResolveAsync(user, userManager);
                request.UserName = profile.UserName;
                request.FirstName = profile.FirstName;
                request.LastName = profile.LastName;
                request.Email = profile.Email;

                return await HandleAsync(request, billingClient);
            })
            .Produces<CreateSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, IMaxioBillingClient billingClient)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.ValidationProblem(
                new Dictionary<string, string[]> { ["planHandle"] = new[] { "A plan handle is required." } });
        }

        var response = new CreateSubscriptionResponse(request.CorrelationId());

        try
        {
            // 1. Ensure the Maxio customer exists for this eShopOnWeb user (idempotent).
            var customer = await billingClient.EnsureCustomerAsync(
                request.UserName, request.FirstName, request.LastName, request.Email);

            // 2. Validate the requested plan exists in the configured product family.
            var plans = await billingClient.ListSubscriptionPlansAsync();
            var plan = plans.FirstOrDefault(p =>
                string.Equals(p.Handle, request.PlanHandle, StringComparison.OrdinalIgnoreCase));
            if (plan == null)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status404NotFound,
                    title: "Plan not found",
                    detail: $"No subscribable plan with handle '{request.PlanHandle}' was found.");
            }

            // 3. Idempotency: if the customer already has a live subscription to this plan,
            //    return it instead of creating a duplicate (protects against double-clicks).
            var existingSubscriptions = await billingClient.ListCustomerSubscriptionsAsync(customer.Id);
            var existing = existingSubscriptions.FirstOrDefault(s =>
                string.Equals(s.ProductHandle, plan.Handle, StringComparison.OrdinalIgnoreCase) &&
                LiveStates.Contains(s.State));
            if (existing != null)
            {
                response.Subscription = MapSubscription(existing);
                return Results.Ok(response);
            }

            // 4. Enroll the customer in the plan.
            var subscription = await billingClient.CreateSubscriptionAsync(
                customer.Reference ?? request.UserName, plan.Handle ?? request.PlanHandle);

            response.Subscription = MapSubscription(subscription);
            return Results.Created($"api/subscriptions/{response.Subscription.Id}", response);
        }
        catch (MaxioApiException ex)
        {
            return MaxioEndpointHelper.MapMaxioError(ex);
        }
    }

    internal static SubscriptionDto MapSubscription(MaxioSubscription subscription) => new()
    {
        Id = subscription.Id,
        State = subscription.State,
        PlanHandle = subscription.ProductHandle,
        PlanName = subscription.ProductName,
        PriceInCents = subscription.ProductPriceInCents,
        NextBillingDate = subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt,
        CreatedAt = subscription.CreatedAt,
        ActivatedAt = subscription.ActivatedAt
    };
}
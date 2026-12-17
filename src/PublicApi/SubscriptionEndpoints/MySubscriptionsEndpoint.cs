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

public class MySubscriptionsEndpoint : IEndpoint<IResult, MySubscriptionsRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (
                ClaimsPrincipal principal,
                UserManager<ApplicationUser> userManager,
                ISubscriptionBillingService billingService,
                CancellationToken cancellationToken) =>
            {
                var caller = await BillingUserResolver.ResolveAsync(principal, userManager);
                return await HandleAsync(new MySubscriptionsRequest(), billingService, caller, cancellationToken);
            })
            .Produces<MySubscriptionsResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(MySubscriptionsRequest request, ISubscriptionBillingService billingService)
    {
        return HandleAsync(request, billingService, null, CancellationToken.None);
    }

    private async Task<IResult> HandleAsync(
        MySubscriptionsRequest request,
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
            var subscriptions = await billingService.GetSubscriptionsAsync(caller, cancellationToken);
            var response = new MySubscriptionsResponse(request.CorrelationId());
            response.Subscriptions.AddRange(subscriptions.Select(subscription => new SubscriptionDto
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
            }));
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
}


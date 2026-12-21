using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Services.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the authenticated caller's subscriptions (all states, most recent first).
/// </summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, ListMySubscriptionsRequest, IMaxioBillingClient>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ClaimsPrincipal user, IMaxioBillingClient billingClient) =>
            {
                var request = new ListMySubscriptionsRequest
                {
                    UserName = user.Identity?.Name ?? string.Empty
                };
                return await HandleAsync(request, billingClient);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ListMySubscriptionsRequest request, IMaxioBillingClient billingClient)
    {
        var response = new ListMySubscriptionsResponse(request.CorrelationId());

        try
        {
            var customer = await billingClient.FindCustomerByReferenceAsync(request.UserName);
            if (customer != null)
            {
                var subscriptions = await billingClient.ListCustomerSubscriptionsAsync(customer.Id);
                response.Subscriptions.AddRange(subscriptions
                    .OrderByDescending(s => s.CreatedAt ?? DateTime.MinValue)
                    .Select(CreateSubscriptionEndpoint.MapSubscription));
            }
        }
        catch (MaxioApiException ex)
        {
            return MaxioEndpointHelper.MapMaxioError(ex);
        }

        return Results.Ok(response);
    }
}
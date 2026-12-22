using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the authenticated caller's subscriptions, read from Maxio (the billing system of
/// record — the result survives restarts of the app's in-memory claim store). Empty when
/// no Maxio customer exists yet for the user.
/// </summary>
public class ListMySubscriptionsEndpoint : IEndpoint<IResult, ListMySubscriptionsRequest, IMaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (IMaxioSubscriptionService subscriptionService, HttpContext http) =>
            {
                // GET endpoints cannot infer a body parameter; the request carries no input.
                // The caller's identity comes from the JWT, never from the request.
                var username = http.User.FindFirst(ClaimTypes.Name)?.Value ?? http.User.Identity?.Name;
                return await HandleListMySubscriptionsAsync(new ListMySubscriptionsRequest(), subscriptionService, username);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    /// <summary>
    /// Interface-convention entry point; the routed overload above supplies the caller's
    /// identity from the JWT, so this one resolves to no identity (401).
    /// </summary>
    public Task<IResult> HandleAsync(ListMySubscriptionsRequest request, IMaxioSubscriptionService subscriptionService) =>
        HandleListMySubscriptionsAsync(request, subscriptionService, username: null);

    private async Task<IResult> HandleListMySubscriptionsAsync(ListMySubscriptionsRequest request, IMaxioSubscriptionService subscriptionService, string? username)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            return Results.Unauthorized();
        }

        var response = new ListMySubscriptionsResponse(request.CorrelationId());

        try
        {
            var subscriptions = await subscriptionService.GetMySubscriptionsAsync(username);
            response.Subscriptions.AddRange(subscriptions.Select(SubscriptionDto.From));
        }
        catch (MaxioBillingException ex)
        {
            return MaxioErrorResults.From(ex);
        }

        return Results.Ok(response);
    }
}
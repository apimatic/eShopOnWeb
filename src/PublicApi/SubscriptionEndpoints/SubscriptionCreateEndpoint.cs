using System;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionCreateEndpoint : IEndpoint<IResult, HttpContext, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext context, ISubscriptionBillingService billingService) => HandleAsync(context, billingService))
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(HttpContext context, ISubscriptionBillingService billingService)
    {
        SubscriptionCreateRequest? request;
        try
        {
            request = await context.Request.ReadFromJsonAsync<SubscriptionCreateRequest>(context.RequestAborted);
        }
        catch (Exception ex) when (ex is JsonException || ex is NotSupportedException)
        {
            return Results.BadRequest(new { error = "A valid JSON request body is required." });
        }

        if (request == null)
        {
            return Results.BadRequest(new { error = "A valid JSON request body is required." });
        }

        if (string.IsNullOrWhiteSpace(request.PlanHandle) || request.PlanHandle.Length > 128)
        {
            return Results.BadRequest(new { error = "A valid planHandle is required." });
        }

        var customer = SubscriptionEndpointSupport.GetCustomer(context);
        if (customer == null)
        {
            return Results.Unauthorized();
        }

        try
        {
            var subscription = await billingService.SubscribeAsync(customer, request.PlanHandle, context.RequestAborted);
            return Results.Ok(subscription);
        }
        catch (SubscriptionBillingException ex)
        {
            return Results.Problem(title: ex.Message, statusCode: (int)ex.StatusCode);
        }
    }
}

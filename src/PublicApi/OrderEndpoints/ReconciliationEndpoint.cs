using System;
using System.Globalization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class ReconciliationEndpoint : IEndpoint
{
    private readonly IPaymentService _paymentService;

    public ReconciliationEndpoint(IPaymentService paymentService)
    {
        _paymentService = paymentService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, HttpContext context) =>
            {
                var fromDate = ParseDate(from, "from");
                var toDate = ParseDate(to, "to");
                var result = await _paymentService.ReconcileAsync(fromDate, toDate, context.RequestAborted);
                return Results.Ok(new ReconciliationResponse
                {
                    From = result.From,
                    To = result.To,
                    Currency = result.Currency,
                    PayPalTransactions = result.PayPalTransactions,
                    Orders = result.Orders,
                    Matched = result.Matched,
                    UnmatchedPayPalTransactions = result.UnmatchedPayPalTransactions,
                    UnmatchedOrders = result.UnmatchedOrders
                });
            })
            .Produces<ReconciliationResponse>()
            .WithTags("OrderEndpoints");
    }

    private static DateTimeOffset ParseDate(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ValidationException($"Query parameter '{name}' is required in ISO-8601 date-time format.");
        }

        if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
        {
            throw new ValidationException($"Query parameter '{name}' must be an ISO-8601 date-time (for example 2026-01-01T00:00:00Z).");
        }

        return parsed;
    }
}

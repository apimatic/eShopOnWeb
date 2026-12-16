using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Services;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class ReconciliationEndpoint : IEndpoint<IResult, ReconciliationRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, PaymentService paymentService) =>
            {
                return await HandleAsync(new ReconciliationRequest { From = from, To = to }, paymentService);
            })
            .Produces<ReconciliationResponse>()
            .WithTags("OrderPaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(ReconciliationRequest request, PaymentService paymentService)
    {
        var from = ParseIsoDateTime(request.From, "from");
        var to = ParseIsoDateTime(request.To, "to");
        if (to <= from)
        {
            throw new PaymentValidationException("The 'to' date-time must be after the 'from' date-time.");
        }

        var report = await paymentService.ReconcileAsync(from, to);
        var response = new ReconciliationResponse
        {
            From = report.From,
            To = report.To,
            PayPalReportedTotalItems = report.PayPalReportedTotalItems,
            PayPalTransactionCount = report.PayPalTransactions.Count,
            OrderCount = report.Orders.Count,
            PayPalTransactions = report.PayPalTransactions.Select(PaymentResponseMapper.ToResponse).ToList(),
            Orders = report.Orders.Select(PaymentResponseMapper.ToResponse).ToList(),
            PayPalOnlyTransactions = report.PayPalOnlyTransactions.Select(PaymentResponseMapper.ToResponse).ToList(),
            EshopOnlyOrders = report.EshopOnlyOrders.Select(PaymentResponseMapper.ToResponse).ToList()
        };
        return Results.Ok(response);
    }

    private static DateTimeOffset ParseIsoDateTime(string? value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new PaymentValidationException($"Query parameter '{parameterName}' is required in ISO-8601 date-time format.");
        }

        if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            throw new PaymentValidationException($"Query parameter '{parameterName}' must be a valid ISO-8601 date-time.");
        }

        return parsed;
    }
}

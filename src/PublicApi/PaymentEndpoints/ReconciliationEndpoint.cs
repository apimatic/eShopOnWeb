using System;
using System.Globalization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class ReconciliationEndpoint : IEndpoint<IResult, ReconciliationRequest, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, IPaymentService paymentService) =>
            {
                if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
                {
                    return Results.BadRequest(new { error = "Both 'from' and 'to' ISO-8601 date-time query parameters are required." });
                }

                if (!TryParseIsoDate(from!, out var fromDate) || !TryParseIsoDate(to!, out var toDate))
                {
                    return Results.BadRequest(new { error = "'from' and 'to' must be valid ISO-8601 date-times." });
                }

                return await HandleAsync(new ReconciliationRequest { From = fromDate, To = toDate }, paymentService);
            })
            .Produces<ReconciliationResponse>()
            .Produces(400)
            .Produces(401)
            .Produces(403)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(ReconciliationRequest request, IPaymentService paymentService)
    {
        var result = await paymentService.ReconcileAsync(request.From, request.To);
        if (!result.Success || result.Value is null)
        {
            return PaymentEndpointResults.Error(result);
        }

        var report = result.Value;
        var response = new ReconciliationResponse(request.CorrelationId())
        {
            From = report.From,
            To = report.To,
            PayPalTransactions = report.PayPalTransactions,
            UnmatchedPayPalTransactions = report.UnmatchedPayPalTransactions,
            EshopOrders = report.EshopOrders,
            UnmatchedEshopOrders = report.UnmatchedEshopOrders
        };
        return Results.Ok(response);
    }

    private static bool TryParseIsoDate(string value, out DateTimeOffset result)
    {
        var normalized = value.Trim();
        if (normalized.Contains(' ') && !normalized.Contains('+') && normalized.Contains('T'))
        {
            normalized = normalized.Replace(" ", "+");
        }

        return DateTimeOffset.TryParse(normalized, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out result);
    }
}

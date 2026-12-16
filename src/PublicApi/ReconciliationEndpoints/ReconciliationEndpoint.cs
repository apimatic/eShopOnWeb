using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.ReconciliationEndpoints;

/// <summary>
/// Operator action: compares PayPal's transactions for a date range with eShop orders.
/// </summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS,
                AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, IPaymentService paymentService) =>
            {
                return await HandleAsync(from, to, paymentService);
            })
            .Produces<ReconciliationReport>()
            .WithTags("ReconciliationEndpoints");
    }

    private static async Task<IResult> HandleAsync(string? from, string? to, IPaymentService paymentService)
    {
        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
        {
            throw new PaymentOperationException(400,
                "Both 'from' and 'to' ISO-8601 date-time query parameters are required.");
        }

        if (!DateTimeOffset.TryParse(from, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var fromDate))
        {
            throw new PaymentOperationException(400, "'from' must be an ISO-8601 date-time.");
        }
        if (!DateTimeOffset.TryParse(to, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var toDate))
        {
            throw new PaymentOperationException(400, "'to' must be an ISO-8601 date-time.");
        }
        if (fromDate > toDate)
        {
            throw new PaymentOperationException(400, "'from' must be earlier than or equal to 'to'.");
        }

        var report = await paymentService.GetReconciliationAsync(fromDate, toDate, CancellationToken.None);
        return Results.Ok(report);
    }
}

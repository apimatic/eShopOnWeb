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
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>
/// Operator action: reconciles PayPal's transactions against eShop orders over a date range.
/// </summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, IPaymentService paymentService, CancellationToken cancellationToken) =>
            {
                if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
                {
                    throw new PaymentException(400, "Both 'from' and 'to' ISO-8601 date-time query parameters are required.");
                }

                from = from.Trim().Replace(' ', '+');
                to = to.Trim().Replace(' ', '+');

                if (!DateTimeOffset.TryParse(from, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var fromDate))
                {
                    throw new PaymentException(400, "'from' must be an ISO-8601 date-time.");
                }

                if (!DateTimeOffset.TryParse(to, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var toDate))
                {
                    throw new PaymentException(400, "'to' must be an ISO-8601 date-time.");
                }

                var report = await paymentService.GetReconciliationAsync(fromDate, toDate, cancellationToken);
                return Results.Ok(report);
            })
            .Produces<ReconciliationReportDto>()
            .WithTags("PaymentEndpoints");
    }
}

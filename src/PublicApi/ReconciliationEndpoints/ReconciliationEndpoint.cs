using System;
using System.Globalization;
using System.Threading.Tasks;
using BlazorShared.Authorization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.ReconciliationEndpoints;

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
            [Authorize(Roles = Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to) =>
            {
                if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
                {
                    throw new PaymentValidationException("Both 'from' and 'to' ISO-8601 date-time query parameters are required.");
                }

                if (!DateTimeOffset.TryParse(
                        from,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                        out var fromDate))
                {
                    throw new PaymentValidationException("The 'from' parameter must be a valid ISO-8601 date-time.");
                }

                if (!DateTimeOffset.TryParse(
                        to,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                        out var toDate))
                {
                    throw new PaymentValidationException("The 'to' parameter must be a valid ISO-8601 date-time.");
                }

                if (fromDate > toDate)
                {
                    throw new PaymentValidationException("The 'from' date-time must be before or equal to 'to'.");
                }

                var report = await _paymentService.ReconcileAsync(fromDate, toDate);
                return Results.Ok(report);
            })
            .Produces<ReconciliationReport>()
            .WithTags("ReconciliationEndpoints");
    }
}

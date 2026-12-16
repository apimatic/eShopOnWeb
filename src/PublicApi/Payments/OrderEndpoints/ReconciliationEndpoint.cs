using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Payments.OrderEndpoints;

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
                    throw new PaymentException(400, "Query parameters 'from' and 'to' are required ISO-8601 date-times.");
                }

                if (!TryParseIsoDate(from, out var fromDate))
                {
                    throw new PaymentException(400, "'from' must be an ISO-8601 date-time.");
                }
                if (!TryParseIsoDate(to, out var toDate))
                {
                    throw new PaymentException(400, "'to' must be an ISO-8601 date-time.");
                }

                var response = await paymentService.GetReconciliationAsync(fromDate, toDate, cancellationToken);
                return Results.Ok(response);
            })
            .Produces<ReconciliationResponse>()
            .WithTags("OrderEndpoints");
    }

    private static bool TryParseIsoDate(string value, out DateTimeOffset result)
    {
        return DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out result);
    }
}

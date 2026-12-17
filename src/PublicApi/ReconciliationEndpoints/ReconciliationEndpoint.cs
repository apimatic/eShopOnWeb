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
using Microsoft.eShopWeb.PublicApi.Payments;

namespace Microsoft.eShopWeb.PublicApi.ReconciliationEndpoints;

public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, PaymentService paymentService, CancellationToken cancellationToken) =>
            {
                return await EndpointResults.ExecuteAsync(async () =>
                {
                    if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
                    {
                        throw new PaymentOperationException(400, "INVALID_DATE_RANGE", "Both 'from' and 'to' query parameters are required in ISO-8601 date-time format.");
                    }
                    if (!TryParseDate(from, out var fromDate) || !TryParseDate(to, out var toDate))
                    {
                        throw new PaymentOperationException(400, "INVALID_DATE_RANGE", "'from' and 'to' must be ISO-8601 date-times, for example 2026-12-01T00:00:00Z.");
                    }

                    var response = await paymentService.ReconcileAsync(fromDate, toDate, cancellationToken);
                    return Results.Ok(response);
                });
            })
            .Produces<ReconciliationResponse>()
            .WithTags("Reconciliation");
    }

    private static bool TryParseDate(string value, out DateTimeOffset result)
    {
        return DateTimeOffset.TryParse(value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out result);
    }
}

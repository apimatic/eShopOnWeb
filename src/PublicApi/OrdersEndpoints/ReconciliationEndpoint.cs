using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrdersEndpoints;

public class ReconciliationEndpoint : IEndpoint<IResult, ReconciliationService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, ReconciliationService service, CancellationToken cancellationToken) =>
            {
                if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
                {
                    throw PaymentApiException.BadRequest("Both 'from' and 'to' ISO-8601 date-times are required.");
                }

                if (!DateTimeOffset.TryParse(from, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var fromDate)
                    || !DateTimeOffset.TryParse(to, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var toDate))
                {
                    throw PaymentApiException.BadRequest("'from' and 'to' must be ISO-8601 date-times.");
                }

                var result = await service.ReconcileAsync(fromDate, toDate, cancellationToken);
                return Results.Ok(result);
            })
            .Produces<ReconciliationResponse>()
            .WithTags("Reconciliation");
    }

    public Task<IResult> HandleAsync(ReconciliationService service)
    {
        throw new NotSupportedException("Use the HTTP route.");
    }
}

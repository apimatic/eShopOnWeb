using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, IPaymentService paymentService, CancellationToken cancellationToken) =>
            {
                var fromRaw = httpContext.Request.Query["from"].ToString();
                var toRaw = httpContext.Request.Query["to"].ToString();

                if (string.IsNullOrWhiteSpace(fromRaw) || string.IsNullOrWhiteSpace(toRaw))
                {
                    throw new PaymentOperationException(400, "Both 'from' and 'to' ISO-8601 date-time query parameters are required.", "INVALID_DATE_RANGE");
                }
                fromRaw = fromRaw.Replace(" ", "+");
                toRaw = toRaw.Replace(" ", "+");
                if (!DateTimeOffset.TryParse(fromRaw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var from)
                    || !DateTimeOffset.TryParse(toRaw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var to))
                {
                    throw new PaymentOperationException(400, "'from' and 'to' must be valid ISO-8601 date-times.", "INVALID_DATE_RANGE");
                }

                var report = await paymentService.ReconcileAsync(from, to, cancellationToken);
                return Results.Ok(report);
            })
            .Produces(StatusCodes.Status200OK)
            .WithTags("ReconciliationEndpoints");
    }
}

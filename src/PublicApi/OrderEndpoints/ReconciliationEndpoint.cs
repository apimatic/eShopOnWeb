using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, OrderPaymentService service, CancellationToken cancellationToken) =>
            {
                var fromText = httpContext.Request.Query["from"].FirstOrDefault();
                var toText = httpContext.Request.Query["to"].FirstOrDefault();

                if (string.IsNullOrWhiteSpace(fromText) || string.IsNullOrWhiteSpace(toText))
                {
                    throw new PaymentOperationException(400, "Both 'from' and 'to' ISO-8601 date-time query parameters are required.");
                }

                if (!DateTimeOffset.TryParse(fromText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var from)
                    || !DateTimeOffset.TryParse(toText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var to))
                {
                    throw new PaymentOperationException(400, "'from' and 'to' must be valid ISO-8601 date-times.");
                }

                var report = await service.GetReconciliationAsync(from, to, cancellationToken);
                return Results.Ok(report);
            })
            .Produces<ReconciliationReportDto>()
            .WithTags("OrderEndpoints");
    }
}


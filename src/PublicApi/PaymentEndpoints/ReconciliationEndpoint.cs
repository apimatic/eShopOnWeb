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

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpRequest http, IOrderPaymentService service, CancellationToken cancellationToken) =>
            {
                var fromText = http.Query["from"].FirstOrDefault();
                var toText = http.Query["to"].FirstOrDefault();
                if (string.IsNullOrWhiteSpace(fromText) || string.IsNullOrWhiteSpace(toText))
                {
                    throw new PaymentOperationException(400, "Query parameters 'from' and 'to' are required in ISO-8601 date-time format.");
                }

                if (!DateTimeOffset.TryParse(fromText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var from)
                    || !DateTimeOffset.TryParse(toText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var to))
                {
                    throw new PaymentOperationException(400, "Query parameters 'from' and 'to' must be valid ISO-8601 date-times.");
                }

                var result = await service.ReconcileAsync(from, to, cancellationToken);
                return Results.Ok(result);
            })
            .Produces<ReconciliationResult>()
            .WithTags("ReconciliationEndpoints");
    }
}

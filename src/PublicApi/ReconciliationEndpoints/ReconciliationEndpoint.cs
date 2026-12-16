using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.ReconciliationEndpoints;

public class ReconciliationEndpoint : IEndpoint<IResult, HttpContext, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS,
                AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, IPaymentService paymentService) =>
            {
                return await HandleAsync(httpContext, paymentService);
            })
            .Produces(StatusCodes.Status200OK)
            .WithTags("ReconciliationEndpoints");
    }

    public async Task<IResult> HandleAsync(HttpContext httpContext, IPaymentService paymentService)
    {
        var fromValue = httpContext.Request.Query["from"].FirstOrDefault();
        var toValue = httpContext.Request.Query["to"].FirstOrDefault();
        var from = PaymentRequestReader.ParseIsoDateTime(fromValue, "from");
        var to = PaymentRequestReader.ParseIsoDateTime(toValue, "to");

        var report = await paymentService.GetReconciliationAsync(from, to, httpContext.RequestAborted);
        return Results.Ok(PaymentResponseBuilder.Reconciliation(report));
    }
}

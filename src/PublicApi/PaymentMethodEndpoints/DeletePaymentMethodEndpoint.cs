using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Services;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

public sealed class DeletePaymentMethodRequest
{
    public int PaymentMethodId { get; set; }
    public string CallerIdentity { get; set; } = string.Empty;
}

public class DeletePaymentMethodEndpoint : IEndpoint<IResult, DeletePaymentMethodRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId:int}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int paymentMethodId, HttpContext httpContext, PaymentService paymentService) =>
            {
                var identity = httpContext.User.Identity?.Name;
                if (string.IsNullOrWhiteSpace(identity))
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(
                    new DeletePaymentMethodRequest
                    {
                        PaymentMethodId = paymentMethodId,
                        CallerIdentity = identity
                    },
                    paymentService);
            })
            .Produces(StatusCodes.Status204NoContent)
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(DeletePaymentMethodRequest request, PaymentService paymentService)
    {
        await paymentService.DeletePaymentMethodAsync(
            request.CallerIdentity,
            request.PaymentMethodId,
            System.Threading.CancellationToken.None);
        return Results.NoContent();
    }
}

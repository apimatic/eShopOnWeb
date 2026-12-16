using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Services;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

public class DeletePaymentMethodEndpoint : IEndpoint<IResult, DeletePaymentMethodEndpoint.DeletePaymentMethodRequest, PayPalPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int paymentMethodId, PayPalPaymentService service) =>
            {
                return await HandleAsync(new DeletePaymentMethodRequest { PaymentMethodId = paymentMethodId }, service);
            })
            .Produces<DeletePaymentMethodResponse>()
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(DeletePaymentMethodRequest request, PayPalPaymentService service)
    {
        await service.DeleteCardAsync(request.PaymentMethodId, System.Threading.CancellationToken.None);
        return Results.Ok(new DeletePaymentMethodResponse
        {
            PaymentMethodId = request.PaymentMethodId,
            Deleted = true
        });
    }

    public class DeletePaymentMethodRequest : BaseRequest
    {
        public int PaymentMethodId { get; set; }
    }

    public class DeletePaymentMethodResponse : BaseResponse
    {
        public int PaymentMethodId { get; set; }
        public bool Deleted { get; set; }
    }
}

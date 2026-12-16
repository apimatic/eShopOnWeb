using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class SavePaymentMethodEndpoint : IEndpoint<IResult, SavePaymentMethodRequest, HttpContext>
{
    private readonly PaymentService _paymentService;

    public SavePaymentMethodEndpoint(PaymentService paymentService)
    {
        _paymentService = paymentService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SavePaymentMethodRequest request, HttpContext httpContext) =>
            {
                return await HandleAsync(request, httpContext);
            })
            .Produces<SavedPaymentMethodDto>(201)
            .WithTags("PaymentMethodEndpoints");
    }

    public Task<IResult> HandleAsync(SavePaymentMethodRequest request, HttpContext httpContext)
    {
        return PaymentEndpointResults.RunAsync(async () =>
        {
            var buyerId = PaymentRequestMapper.GetBuyerId(httpContext);
            var input = PaymentRequestMapper.ToSaveCardInput(request);
            var method = await _paymentService.SavePaymentMethodAsync(buyerId, input, httpContext.RequestAborted);
            return Results.Created($"api/payment-methods/{method.PaymentMethodId}", method);
        });
    }
}

public class ListPaymentMethodsEndpoint : IEndpoint<IResult, HttpContext>
{
    private readonly PaymentService _paymentService;

    public ListPaymentMethodsEndpoint(PaymentService paymentService)
    {
        _paymentService = paymentService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext) =>
            {
                return await HandleAsync(httpContext);
            })
            .Produces<object>()
            .WithTags("PaymentMethodEndpoints");
    }

    public Task<IResult> HandleAsync(HttpContext httpContext)
    {
        return PaymentEndpointResults.RunAsync(async () =>
        {
            var buyerId = PaymentRequestMapper.GetBuyerId(httpContext);
            var methods = await _paymentService.GetPaymentMethodsAsync(buyerId, httpContext.RequestAborted);
            return Results.Ok(new { paymentMethods = methods, count = methods.Count });
        });
    }
}

public class DeletePaymentMethodEndpoint : IEndpoint<IResult, int, HttpContext>
{
    private readonly PaymentService _paymentService;

    public DeletePaymentMethodEndpoint(PaymentService paymentService)
    {
        _paymentService = paymentService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int paymentMethodId, HttpContext httpContext) =>
            {
                return await HandleAsync(paymentMethodId, httpContext);
            })
            .Produces<object>()
            .WithTags("PaymentMethodEndpoints");
    }

    public Task<IResult> HandleAsync(int paymentMethodId, HttpContext httpContext)
    {
        return PaymentEndpointResults.RunAsync(async () =>
        {
            var buyerId = PaymentRequestMapper.GetBuyerId(httpContext);
            await _paymentService.DeletePaymentMethodAsync(buyerId, paymentMethodId, httpContext.RequestAborted);
            return Results.Ok(new { paymentMethodId, deleted = true });
        });
    }
}

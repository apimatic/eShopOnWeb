using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

public sealed class CreatePaymentMethodRequest : CardDetailsRequest
{
}

public sealed class PaymentMethodDto
{
    public int PaymentMethodId { get; set; }
    public string Brand { get; set; } = string.Empty;
    public string Last4 { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string Alias { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }

    public static PaymentMethodDto FromEntity(PaymentMethod method)
    {
        return new PaymentMethodDto
        {
            PaymentMethodId = method.Id,
            Brand = method.Brand ?? string.Empty,
            Last4 = method.Last4 ?? string.Empty,
            Expiry = method.Expiry ?? string.Empty,
            Alias = method.Alias ?? string.Empty,
            CreatedAt = method.CreatedAt
        };
    }
}

public sealed class CreatePaymentMethodResponse : BaseResponse
{
    public int PaymentMethodId { get; set; }
    public string Brand { get; set; } = string.Empty;
    public string Last4 { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string Alias { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class ListPaymentMethodsResponse : BaseResponse
{
    public List<PaymentMethodDto> PaymentMethods { get; set; } = new();
}

public sealed class DeletePaymentMethodRequest : BaseRequest
{
    public int PaymentMethodId { get; set; }

    public DeletePaymentMethodRequest() { }

    public DeletePaymentMethodRequest(int paymentMethodId)
    {
        PaymentMethodId = paymentMethodId;
    }
}

public sealed class DeletePaymentMethodResponse : BaseResponse
{
    public int PaymentMethodId { get; set; }
    public bool Deleted { get; set; } = true;
    public string Status { get; set; } = "Deleted";
}

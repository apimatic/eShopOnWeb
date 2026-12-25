using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models;

namespace MaxioAdvancedBilling.Errors;

public sealed class CreateProductPricePointError : ApiError
{
    private readonly Optional<ProductPricePointErrorResponseCreateProductPricePoint> _productPricePointErrorResponseCreateProductPricePointValue;

    private CreateProductPricePointError(Optional<ProductPricePointErrorResponseCreateProductPricePoint> productPricePointErrorResponseCreateProductPricePointValue,
        Optional<RawError> fallback) : base(fallback)
    {
        _productPricePointErrorResponseCreateProductPricePointValue =
            productPricePointErrorResponseCreateProductPricePointValue;
    }

    private static CreateProductPricePointError AsProductPricePointErrorResponseCreateProductPricePoint(ProductPricePointErrorResponseCreateProductPricePoint value) =>
        new(Optional<ProductPricePointErrorResponseCreateProductPricePoint>.Some(value), default);

    private static CreateProductPricePointError AsFallback(RawError value) =>
        new(default, Optional<RawError>.Some(value));

    public bool TryGetProductPricePointErrorResponseCreateProductPricePoint([NotNullWhen(true)] out ProductPricePointErrorResponseCreateProductPricePoint? value) =>
        _productPricePointErrorResponseCreateProductPricePointValue.TryGetValue(out value);

    public TResult Match<TResult>(Func<ProductPricePointErrorResponseCreateProductPricePoint, TResult> onProductPricePointErrorResponseCreateProductPricePoint,
        Func<RawError, TResult> otherwise) =>
        this switch
        {
            _ when TryGetProductPricePointErrorResponseCreateProductPricePoint(
                out var productPricePointErrorResponseCreateProductPricePointValue) => onProductPricePointErrorResponseCreateProductPricePoint(
                productPricePointErrorResponseCreateProductPricePointValue),
            _ when TryGetRawError(out var fallback) => otherwise(fallback),
            _ => throw new InvalidOperationException($"{nameof(CreateProductPricePointError)} holds no value.")
        };

    public void Match(Action<ProductPricePointErrorResponseCreateProductPricePoint> onProductPricePointErrorResponseCreateProductPricePoint,
        Action<RawError> otherwise)
    {
        if (TryGetProductPricePointErrorResponseCreateProductPricePoint(
            out var productPricePointErrorResponseCreateProductPricePointValue)) onProductPricePointErrorResponseCreateProductPricePoint(
            productPricePointErrorResponseCreateProductPricePointValue);
        else if (TryGetRawError(out var fallback)) otherwise(fallback);
        else throw new InvalidOperationException($"{nameof(CreateProductPricePointError)} holds no value.");
    }

    private static Task<CreateProductPricePointError> Create(FailedResponse response) =>
        response.StatusCode switch
        {
            422 => response.Json<ProductPricePointErrorResponseCreateProductPricePoint>().As(
                AsProductPricePointErrorResponseCreateProductPricePoint),
            _ => response.RawBody().As(AsFallback)
        };

    internal static ApiErrorResponse<CreateProductPricePointError> Response { get; } = new(Create);
}

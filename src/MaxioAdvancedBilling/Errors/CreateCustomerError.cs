using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models;

namespace MaxioAdvancedBilling.Errors;

public sealed class CreateCustomerError : ApiError
{
    private readonly Optional<CustomerErrorResponseModel> _customerErrorResponseModelValue;

    private CreateCustomerError(Optional<CustomerErrorResponseModel> customerErrorResponseModelValue,
        Optional<RawError> fallback) : base(fallback)
    {
        _customerErrorResponseModelValue = customerErrorResponseModelValue;
    }

    private static CreateCustomerError AsCustomerErrorResponseModel(CustomerErrorResponseModel value) =>
        new(Optional<CustomerErrorResponseModel>.Some(value), default);

    private static CreateCustomerError AsFallback(RawError value) => new(default, Optional<RawError>.Some(value));

    public bool TryGetCustomerErrorResponseModel([NotNullWhen(true)] out CustomerErrorResponseModel? value) =>
        _customerErrorResponseModelValue.TryGetValue(out value);

    public TResult Match<TResult>(Func<CustomerErrorResponseModel, TResult> onCustomerErrorResponseModel,
        Func<RawError, TResult> otherwise) =>
        this switch
        {
            _ when TryGetCustomerErrorResponseModel(
                out var customerErrorResponseModelValue) => onCustomerErrorResponseModel(
                customerErrorResponseModelValue),
            _ when TryGetRawError(out var fallback) => otherwise(fallback),
            _ => throw new InvalidOperationException($"{nameof(CreateCustomerError)} holds no value.")
        };

    public void Match(Action<CustomerErrorResponseModel> onCustomerErrorResponseModel, Action<RawError> otherwise)
    {
        if (TryGetCustomerErrorResponseModel(out var customerErrorResponseModelValue)) onCustomerErrorResponseModel(
            customerErrorResponseModelValue);
        else if (TryGetRawError(out var fallback)) otherwise(fallback);
        else throw new InvalidOperationException($"{nameof(CreateCustomerError)} holds no value.");
    }

    private static Task<CreateCustomerError> Create(FailedResponse response) =>
        response.StatusCode switch
        {
            422 => response.Json<CustomerErrorResponseModel>().As(AsCustomerErrorResponseModel),
            _ => response.RawBody().As(AsFallback)
        };

    internal static ApiErrorResponse<CreateCustomerError> Response { get; } = new(Create);
}

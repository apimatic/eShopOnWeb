using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models;

namespace MaxioAdvancedBilling.Errors;

public sealed class UpdateCustomerError : ApiError
{
    private readonly Optional<CustomerErrorResponseModel> _customerErrorResponseModelValue;

    private readonly Optional<RawError> _noContentValue;

    private UpdateCustomerError(Optional<CustomerErrorResponseModel> customerErrorResponseModelValue,
        Optional<RawError> noContentValue,
        Optional<RawError> fallback) : base(fallback)
    {
        _customerErrorResponseModelValue = customerErrorResponseModelValue;
        _noContentValue = noContentValue;
    }

    private static UpdateCustomerError AsCustomerErrorResponseModel(CustomerErrorResponseModel value) =>
        new(Optional<CustomerErrorResponseModel>.Some(value), default, default);

    private static UpdateCustomerError AsNoContent(RawError value) =>
        new(default, Optional<RawError>.Some(value), default);

    private static UpdateCustomerError AsFallback(RawError value) =>
        new(default, default, Optional<RawError>.Some(value));

    public bool TryGetCustomerErrorResponseModel([NotNullWhen(true)] out CustomerErrorResponseModel? value) =>
        _customerErrorResponseModelValue.TryGetValue(out value);

    public bool TryGetNoContent([NotNullWhen(true)] out RawError? value) => _noContentValue.TryGetValue(out value);

    public TResult Match<TResult>(Func<CustomerErrorResponseModel, TResult> onCustomerErrorResponseModel,
        Func<RawError, TResult> onNoContent,
        Func<RawError, TResult> otherwise) =>
        this switch
        {
            _ when TryGetCustomerErrorResponseModel(
                out var customerErrorResponseModelValue) => onCustomerErrorResponseModel(
                customerErrorResponseModelValue),
            _ when TryGetNoContent(out var noContentValue) => onNoContent(noContentValue),
            _ when TryGetRawError(out var fallback) => otherwise(fallback),
            _ => throw new InvalidOperationException($"{nameof(UpdateCustomerError)} holds no value.")
        };

    public void Match(Action<CustomerErrorResponseModel> onCustomerErrorResponseModel,
        Action<RawError> onNoContent,
        Action<RawError> otherwise)
    {
        if (TryGetCustomerErrorResponseModel(out var customerErrorResponseModelValue)) onCustomerErrorResponseModel(
            customerErrorResponseModelValue);
        else if (TryGetNoContent(out var noContentValue)) onNoContent(noContentValue);
        else if (TryGetRawError(out var fallback)) otherwise(fallback);
        else throw new InvalidOperationException($"{nameof(UpdateCustomerError)} holds no value.");
    }

    private static Task<UpdateCustomerError> Create(FailedResponse response) =>
        response.StatusCode switch
        {
            404 => response.RawBody().As(AsNoContent),
            422 => response.Json<CustomerErrorResponseModel>().As(AsCustomerErrorResponseModel),
            _ => response.RawBody().As(AsFallback)
        };

    internal static ApiErrorResponse<UpdateCustomerError> Response { get; } = new(Create);
}

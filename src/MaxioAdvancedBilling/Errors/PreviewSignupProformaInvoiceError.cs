using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models;

namespace MaxioAdvancedBilling.Errors;

public sealed class PreviewSignupProformaInvoiceError : ApiError
{
    private readonly Optional<ErrorArrayMapResponseModel> _errorArrayMapResponseModelValue;

    private readonly Optional<ProformaBadRequestErrorResponseModel> _proformaBadRequestErrorResponseModelValue;

    private PreviewSignupProformaInvoiceError(Optional<ErrorArrayMapResponseModel> errorArrayMapResponseModelValue,
        Optional<ProformaBadRequestErrorResponseModel> proformaBadRequestErrorResponseModelValue,
        Optional<RawError> fallback) : base(fallback)
    {
        _errorArrayMapResponseModelValue = errorArrayMapResponseModelValue;
        _proformaBadRequestErrorResponseModelValue = proformaBadRequestErrorResponseModelValue;
    }

    private static PreviewSignupProformaInvoiceError AsErrorArrayMapResponseModel(ErrorArrayMapResponseModel value) =>
        new(Optional<ErrorArrayMapResponseModel>.Some(value), default, default);

    private static PreviewSignupProformaInvoiceError AsProformaBadRequestErrorResponseModel(ProformaBadRequestErrorResponseModel value) =>
        new(default, Optional<ProformaBadRequestErrorResponseModel>.Some(value), default);

    private static PreviewSignupProformaInvoiceError AsFallback(RawError value) =>
        new(default, default, Optional<RawError>.Some(value));

    public bool TryGetErrorArrayMapResponseModel([NotNullWhen(true)] out ErrorArrayMapResponseModel? value) =>
        _errorArrayMapResponseModelValue.TryGetValue(out value);

    public bool TryGetProformaBadRequestErrorResponseModel([NotNullWhen(true)] out ProformaBadRequestErrorResponseModel? value) =>
        _proformaBadRequestErrorResponseModelValue.TryGetValue(out value);

    public TResult Match<TResult>(Func<ErrorArrayMapResponseModel, TResult> onErrorArrayMapResponseModel,
        Func<ProformaBadRequestErrorResponseModel, TResult> onProformaBadRequestErrorResponseModel,
        Func<RawError, TResult> otherwise) =>
        this switch
        {
            _ when TryGetErrorArrayMapResponseModel(
                out var errorArrayMapResponseModelValue) => onErrorArrayMapResponseModel(
                errorArrayMapResponseModelValue),
            _ when TryGetProformaBadRequestErrorResponseModel(
                out var proformaBadRequestErrorResponseModelValue) => onProformaBadRequestErrorResponseModel(
                proformaBadRequestErrorResponseModelValue),
            _ when TryGetRawError(out var fallback) => otherwise(fallback),
            _ => throw new InvalidOperationException($"{nameof(PreviewSignupProformaInvoiceError)} holds no value.")
        };

    public void Match(Action<ErrorArrayMapResponseModel> onErrorArrayMapResponseModel,
        Action<ProformaBadRequestErrorResponseModel> onProformaBadRequestErrorResponseModel,
        Action<RawError> otherwise)
    {
        if (TryGetErrorArrayMapResponseModel(out var errorArrayMapResponseModelValue)) onErrorArrayMapResponseModel(
            errorArrayMapResponseModelValue);
        else if (TryGetProformaBadRequestErrorResponseModel(
            out var proformaBadRequestErrorResponseModelValue)) onProformaBadRequestErrorResponseModel(
            proformaBadRequestErrorResponseModelValue);
        else if (TryGetRawError(out var fallback)) otherwise(fallback);
        else throw new InvalidOperationException($"{nameof(PreviewSignupProformaInvoiceError)} holds no value.");
    }

    private static Task<PreviewSignupProformaInvoiceError> Create(FailedResponse response) =>
        response.StatusCode switch
        {
            400 => response.Json<ProformaBadRequestErrorResponseModel>().As(AsProformaBadRequestErrorResponseModel),
            422 => response.Json<ErrorArrayMapResponseModel>().As(AsErrorArrayMapResponseModel),
            _ => response.RawBody().As(AsFallback)
        };

    internal static ApiErrorResponse<PreviewSignupProformaInvoiceError> Response { get; } = new(Create);
}

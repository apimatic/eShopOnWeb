using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models;

namespace MaxioAdvancedBilling.Errors;

public sealed class UpdateScheduledRenewalConfigurationItemError : ApiError
{
    private readonly Optional<ErrorListResponseModel> _errorListResponseModelValue;

    private UpdateScheduledRenewalConfigurationItemError(Optional<ErrorListResponseModel> errorListResponseModelValue,
        Optional<RawError> fallback) : base(fallback)
    {
        _errorListResponseModelValue = errorListResponseModelValue;
    }

    private static UpdateScheduledRenewalConfigurationItemError AsErrorListResponseModel(ErrorListResponseModel value) =>
        new(Optional<ErrorListResponseModel>.Some(value), default);

    private static UpdateScheduledRenewalConfigurationItemError AsFallback(RawError value) =>
        new(default, Optional<RawError>.Some(value));

    public bool TryGetErrorListResponseModel([NotNullWhen(true)] out ErrorListResponseModel? value) =>
        _errorListResponseModelValue.TryGetValue(out value);

    public TResult Match<TResult>(Func<ErrorListResponseModel, TResult> onErrorListResponseModel,
        Func<RawError, TResult> otherwise) =>
        this switch
        {
            _ when TryGetErrorListResponseModel(out var errorListResponseModelValue) => onErrorListResponseModel(
                errorListResponseModelValue),
            _ when TryGetRawError(out var fallback) => otherwise(fallback),
            _ => throw new InvalidOperationException(
                $"{nameof(UpdateScheduledRenewalConfigurationItemError)} holds no value.")
        };

    public void Match(Action<ErrorListResponseModel> onErrorListResponseModel, Action<RawError> otherwise)
    {
        if (TryGetErrorListResponseModel(out var errorListResponseModelValue)) onErrorListResponseModel(
            errorListResponseModelValue);
        else if (TryGetRawError(out var fallback)) otherwise(fallback);
        else throw new InvalidOperationException(
            $"{nameof(UpdateScheduledRenewalConfigurationItemError)} holds no value.");
    }

    private static Task<UpdateScheduledRenewalConfigurationItemError> Create(FailedResponse response) =>
        response.StatusCode switch
        {
            422 => response.Json<ErrorListResponseModel>().As(AsErrorListResponseModel),
            _ => response.RawBody().As(AsFallback)
        };

    internal static ApiErrorResponse<UpdateScheduledRenewalConfigurationItemError> Response { get; } = new(Create);
}

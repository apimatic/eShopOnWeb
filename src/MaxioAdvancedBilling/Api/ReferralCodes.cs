using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Core.Request;
using MaxioAdvancedBilling.Core.Response;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.ReferralCodes;

namespace MaxioAdvancedBilling.Api;

public sealed class ReferralCodes
{
    private readonly RawClient _rawClient;
    private readonly Server _server;
    private readonly AuthSchemes _auth;

    internal ReferralCodes(RawClient rawClient, Server server, AuthSchemes auth)
    {
        _rawClient = rawClient;
        _server = server;
        _auth = auth;
    }

    /// <summary>
    /// Validate Referral Code
    /// </summary>
    /// <param name="request">The operation's inputs</param>
    /// <param name="requestOptions">Per-request options that change the timeout, the number of retries, the headers, the log level or the hooks for this call</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A <see cref="Task{TResult}"/> of <see cref="ReferralValidationResponse"/> instance.</returns>
    /// <exception cref="ApiException{TError}"> of <see cref="ValidateReferralCodeError"/> when the server returns an error response.</exception>
    /// <remarks>
    /// Validates whether a referral code is valid and applicable within your site. This method is useful for validating referral codes that are entered by a customer.
    /// <para>
    /// For more information, see <see href="https://docs.maxio.com/hc/en-us/articles/24286981223693-Understanding-Referrals">Understanding Referrals</see> in the product documentation.
    /// </para>
    /// </remarks>
    public Task<ReferralValidationResponse> ValidateReferralCode(ValidateReferralCodeRequest request,
        RequestOptions? requestOptions = null,
        CancellationToken cancellationToken = default) =>
        _rawClient.Execute(
            _server.Production("/referral_codes/validate.json"),
            [],
            [new Param("code", request.Code)],
            [],
            HttpMethod.Get,
            EmptyBody.Instance,
            JsonResponse.Create<ReferralValidationResponse>(),
            ValidateReferralCodeError.Response,
            _auth.BasicAuth,
            requestOptions,
            cancellationToken);

    /// <summary>
    /// Validate Referral Code
    /// </summary>
    /// <param name="request">The operation's inputs</param>
    /// <param name="requestOptions">Per-request options that change the timeout, the number of retries, the headers, the log level or the hooks for this call</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>A <see cref="Task{TResult}"/> of <see cref="ApiResult{T1, T2}"/> of <see cref="ReferralValidationResponse"/> of <see cref="ValidateReferralCodeError"/> instance.</returns>
    /// <remarks>
    /// Validates whether a referral code is valid and applicable within your site. This method is useful for validating referral codes that are entered by a customer.
    /// <para>
    /// For more information, see <see href="https://docs.maxio.com/hc/en-us/articles/24286981223693-Understanding-Referrals">Understanding Referrals</see> in the product documentation.
    /// </para>
    /// </remarks>
    public Task<ApiResult<ReferralValidationResponse, ValidateReferralCodeError>> ValidateReferralCodeAsResult(ValidateReferralCodeRequest request,
        RequestOptions? requestOptions = null,
        CancellationToken cancellationToken = default) =>
        _rawClient.ExecuteResult(
            _server.Production("/referral_codes/validate.json"),
            [],
            [new Param("code", request.Code)],
            [],
            HttpMethod.Get,
            EmptyBody.Instance,
            JsonResponse.Create<ReferralValidationResponse>(),
            ValidateReferralCodeError.Response,
            _auth.BasicAuth,
            requestOptions,
            cancellationToken);
}

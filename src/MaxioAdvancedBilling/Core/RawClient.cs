using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Authentication;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Hooks;
using MaxioAdvancedBilling.Core.Logging;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Core.Pagination;
using MaxioAdvancedBilling.Core.Pagination.States;
using MaxioAdvancedBilling.Core.Request;
using MaxioAdvancedBilling.Core.Response;

namespace MaxioAdvancedBilling.Core;

internal sealed class RawClient
{
    private readonly HeadersFactory _headerFactory;
    private readonly HttpClient _httpClient;
    private readonly UriFactory _uriFactory;
    private readonly RetryPolicy _retryPolicy;
    private readonly SendTimeout _sendTimeout;
    private readonly HttpLogger _httpLogger;
    private readonly IReadOnlyList<SdkHook> _hooks;
    private readonly ResponseContextFactory _responseContexts;

    public RawClient(HttpClient httpClient, UriFactory uriFactory, HeadersFactory headerFactory,
        RetryPolicy retryPolicy, SendTimeout sendTimeout, HttpLogger httpLogger,
        IReadOnlyList<SdkHook> hooks, ResponseContextFactory responseContexts)
    {
        _httpClient = httpClient;
        _uriFactory = uriFactory;
        _headerFactory = headerFactory;
        _retryPolicy = retryPolicy;
        _sendTimeout = sendTimeout;
        _httpLogger = httpLogger;
        _hooks = hooks;
        _responseContexts = responseContexts;
    }

    public Task<ApiResult<TResponse, TError>> ExecuteResult<TResponse, TError>(
        UrlTemplate urlTemplate,
        IReadOnlyCollection<TemplateParam> templateParameters,
        IReadOnlyCollection<Param> queryParameters,
        IReadOnlyCollection<HeaderParam> headerParameters,
        HttpMethod httpMethod,
        IRequest body,
        IResponse<TResponse> response,
        IErrorResponse<TError> errorResponse,
        IAuthScheme auth,
        RequestOptions? requestOptions,
        CancellationToken cancellationToken) =>
        ExecuteResult(
            new ApiRequest(
                urlTemplate,
                templateParameters,
                queryParameters,
                headerParameters,
                httpMethod,
                body,
                auth),
            ResponseMappers.Create(response, errorResponse),
            requestOptions,
            cancellationToken);

    public async Task<TResponse> Execute<TResponse, TError>(
        UrlTemplate urlTemplate,
        IReadOnlyCollection<TemplateParam> templateParameters,
        IReadOnlyCollection<Param> queryParameters,
        IReadOnlyCollection<HeaderParam> headerParameters,
        HttpMethod httpMethod,
        IRequest body,
        IResponse<TResponse> response,
        IErrorResponse<TError> errorResponse,
        IAuthScheme auth,
        RequestOptions? requestOptions,
        CancellationToken cancellationToken) =>
        (await ExecuteResult(
            urlTemplate,
            templateParameters,
            queryParameters,
            headerParameters,
            httpMethod,
            body,
            response,
            errorResponse,
            auth,
            requestOptions,
            cancellationToken).ConfigureAwait(false)).GetResponseOrThrow();

    public Pageable<TResponse, TItem> ExecutePaged<TResponse, TState, TItem, TError>(
        TState initialState,
        Func<TState, ApiRequest> requestFactory,
        Func<TResponse, IReadOnlyList<TItem>?> itemsSelector,
        ResponseMappers<TResponse, TError> mappers,
        RequestOptions? requestOptions,
        CancellationToken cancellationToken)
        where TState : IPageState<TResponse, TState>
    {
        var pages = ExecutePagedResult(initialState, requestFactory, itemsSelector, mappers,
            requestOptions, cancellationToken);
        return new Pageable<TResponse, TItem>(ThrowOnError(pages.AsPages(cancellationToken), cancellationToken), itemsSelector);

        static async IAsyncEnumerable<TResponse> ThrowOnError(
            IAsyncEnumerable<ApiResult<TResponse, TError>> pages,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var result in pages.WithCancellation(cancellationToken).ConfigureAwait(false))
                yield return result.GetResponseOrThrow();
        }
    }

    public Pageable<ApiResult<TResponse, TError>, TItem> ExecutePagedResult<TResponse, TState, TItem, TError>(
        TState initialState,
        Func<TState, ApiRequest> requestFactory,
        Func<TResponse, IReadOnlyList<TItem>?> itemsSelector,
        ResponseMappers<TResponse, TError> mappers,
        RequestOptions? requestOptions,
        CancellationToken cancellationToken)
        where TState : IPageState<TResponse, TState>
    {
        var pages = Paginate(initialState, requestFactory, itemsSelector,
            (request, ct) => ExecuteResult(request, mappers, requestOptions, ct), cancellationToken);

        return new Pageable<ApiResult<TResponse, TError>, TItem>(pages, apiResult =>
            apiResult.TryGetResponse(out var page) ? itemsSelector(page) : null);

        static async IAsyncEnumerable<ApiResult<TResponse, TError>> Paginate(
            TState initialState,
            Func<TState, ApiRequest> requestFactory,
            Func<TResponse, IReadOnlyList<TItem>?> itemsSelector,
            Func<ApiRequest, CancellationToken, Task<ApiResult<TResponse, TError>>> execute,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var state = initialState;

            while (true)
            {
                var result = await execute(requestFactory(state), cancellationToken)
                    .ConfigureAwait(false);

                yield return result;

                if (!result.TryGetResponse(out var page))
                    yield break;

                var next = state.Next(page, result.Headers, itemsSelector(page)?.Count ?? 0);
                if (next is null)
                    yield break;

                state = next;
            }
        }
    }

    private async Task<ApiResult<TResponse, TError>> ExecuteResult<TResponse, TError>(
        ApiRequest request,
        ResponseMappers<TResponse, TError> mappers,
        RequestOptions? requestOptions,
        CancellationToken cancellationToken)
    {
        var uri = _uriFactory.Create(request.UrlTemplate, request.QueryParameters, request.TemplateParameters);
        var headers = _headerFactory.Create(request.HeaderParameters, requestOptions?.Headers ?? []);

        var log = _httpLogger.Begin(request.HttpMethod, uri, requestOptions);

        var hooks = requestOptions?.Hooks is { Count: > 0 } perCallHooks
            ? [.. _hooks, .. perCallHooks]
            : _hooks;
        var hookContext = new HookContext { Method = request.HttpMethod, Uri = uri, RequestOptions = requestOptions };
        var callContext = CallContext.For(request.HttpMethod, uri);

        try
        {
            var timeout = _sendTimeout.For(requestOptions);

            // The response is not disposed of here: on success its lifetime is owned by IResponse.Map
            // (buffered responses dispose it immediately, streaming ones hand it to their iterator);
            // the error path below owns disposal explicitly.
            var httpResponse = await _retryPolicy.Execute(request, log, requestOptions, async () =>
            {
                using var httpRequest = new HttpRequestMessage(request.HttpMethod, uri);
                httpRequest.Content = request.Body.Get();
                httpRequest.Headers.AddRange(headers);
                AuthOutcome outcome;
                try
                {
                    outcome = await request.Auth.Apply(httpRequest, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is not AuthSchemeException)
                {
                    throw AuthSchemeException.Faulted(callContext, ex);
                }

                if (outcome.TryGetUnsatisfied(out var unsatisfied))
                    throw AuthSchemeException.Unsatisfied(callContext, unsatisfied);

                await hooks.BeforeRequest(httpRequest, hookContext, cancellationToken).ConfigureAwait(false);

                HttpResponseMessage httpResponse;
                using (var window = timeout.Start(cancellationToken))
                {
                    try
                    {
                        await log.RequestSending(httpRequest).ConfigureAwait(false);

                        httpResponse = await _httpClient
                            .SendAsync(httpRequest, mappers.Success.Completion, window.Token)
                            .ConfigureAwait(false);
#if !NET
                        httpResponse.Content ??= new ByteArrayContent([]);
#endif

                        if (!httpResponse.IsSuccessStatusCode)
                            await httpResponse.LoadIntoBuffer(window.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException ex) when (window.TryGetElapsed(out var limit))
                    {
                        return SendOutcome.Failed(SdkTimeoutException.For(callContext, limit,
                            $"{callContext} received no response within {limit.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s.", ex));
                    }
                    catch (TaskCanceledException ex) when (ex.InnerException is TimeoutException timedOut
                        && !cancellationToken.IsCancellationRequested)
                    {
                        return SendOutcome.Failed(_httpClient.Timeout == Timeout.InfiniteTimeSpan
                            ? new SdkConnectionException(callContext, $"{callContext} received no response: {timedOut.Message}", ex)
                            : SdkTimeoutException.For(callContext, _httpClient.Timeout,
                                $"{callContext} received no response within {_httpClient.Timeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s.", ex));
                    }
                    catch (HttpRequestException ex)
                    {
                        return SendOutcome.Failed(
                            new SdkConnectionException(callContext, $"{callContext} received no response: {ex.Message}", ex));
                    }
                }

                try
                {
                    log.ResponseReceived(httpResponse, httpResponse.IsSuccessStatusCode);
                    if (httpResponse.StatusCode == HttpStatusCode.Unauthorized && request.Auth is IRevocableAuthScheme revocable)
                        await revocable.Invalidate(httpRequest, cancellationToken).ConfigureAwait(false);

                    await hooks.AfterResponse(httpResponse, hookContext, cancellationToken).ConfigureAwait(false);

                    return SendOutcome.Responded(httpResponse);
                }
                catch
                {
                    httpResponse.Dispose();
                    throw;
                }
            }, cancellationToken).ConfigureAwait(false);

            // Capture before IResponse.Map runs — buffered responses dispose the message inside Map.
            var statusCode = httpResponse.StatusCode;
            var responseHeaders = httpResponse.Headers;
            var contentType = httpResponse.Content.Headers.ContentType;
            var responseContext = _responseContexts.Create(httpResponse, callContext);

            if (httpResponse.IsSuccessStatusCode)
            {
                var value = await mappers.Success.Map(responseContext, cancellationToken).ConfigureAwait(false);
                return ApiResult<TResponse, TError>.Success(callContext, value, statusCode, responseHeaders, contentType);
            }

            using (httpResponse)
            {
                var error = await mappers.Error.Map(responseContext, cancellationToken).ConfigureAwait(false);
                return ApiResult<TResponse, TError>.Failure(callContext, error, statusCode, responseHeaders, contentType);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            log.Failed(ex);
            throw;
        }
    }
}

file static class HttpResponseMessageExtensions
{
    extension(HttpResponseMessage response)
    {
        public async Task LoadIntoBuffer(CancellationToken cancellationToken)
        {
            try
            {
                using (cancellationToken.Register(response.Dispose))
                    await response.Content.LoadIntoBufferAsync(cancellationToken).ConfigureAwait(false);

                cancellationToken.ThrowIfCancellationRequested();
            }
            catch
            {
                response.Dispose();
                cancellationToken.ThrowIfCancellationRequested();
                throw;
            }
        }
    }
}

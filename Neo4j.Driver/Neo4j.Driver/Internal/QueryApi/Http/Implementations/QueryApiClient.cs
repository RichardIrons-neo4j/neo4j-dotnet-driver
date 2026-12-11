// Copyright (c) "Neo4j"
// Neo4j Sweden AB [https://neo4j.com]
// 
// Licensed under the Apache License, Version 2.0 (the "License").
// You may not use this file except in compliance with the License.
// You may obtain a copy of the License at
// 
//     http://www.apache.org/licenses/LICENSE-2.0
// 
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.

#nullable enable

using System;
using System.Buffers;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Neo4j.Driver.Internal.QueryApi;

internal class QueryApiClient : IQueryApiClient
{
    private readonly IQueryApiEventParser _eventParser;
    private readonly IQueryApiFailureReader _failureReader;
    private readonly IQueryApiHttpTransport _httpTransport;
    private readonly IJsonDeserializer _jsonDeserializer;
    private readonly ISecurityExceptionNotifier _securityExceptionNotifier;
    private readonly IServerDiscovery _serverDiscovery;

    public QueryApiClient(
        IServerDiscovery serverDiscovery,
        IQueryApiHttpTransport httpTransport,
        IJsonDeserializer jsonDeserializer,
        IQueryApiFailureReader failureReader,
        IQueryApiEventParser eventParser,
        ISecurityExceptionNotifier securityExceptionNotifier)
    {
        _serverDiscovery = serverDiscovery;
        _httpTransport = httpTransport;
        _jsonDeserializer = jsonDeserializer;
        _failureReader = failureReader;
        _eventParser = eventParser;
        _securityExceptionNotifier = securityExceptionNotifier;
    }

    public async Task<QueryApiResult<TBody>> ExecuteAsync<TBody>(
        QueryApiRequest request,
        CancellationToken cancellationToken = default)
        where TBody : QueryApiResponse, new()
    {
        var received = await SendAndReadAsync<TBody>(request, cancellationToken).ConfigureAwait(false);

        if (received.Failure is not null)
        {
            throw received.Failure;
        }

        return new QueryApiResult<TBody>(received.Body ?? throw UnparseableResponse(received.Json), received.Headers);
    }

    public async Task ExecuteAsync(QueryApiRequest request, CancellationToken cancellationToken = default)
    {
        var received = await SendAndReadAsync<ErrorsOnlyBody>(request, cancellationToken).ConfigureAwait(false);

        if (received.Failure is not null)
        {
            throw received.Failure;
        }
    }

    public async Task<QueryApiQueryResponse> ExecuteQueryAsync(
        QueryApiRequest request,
        CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.IsSuccessStatusCode && IsJsonl(response))
        {
            return await StreamAsync(response, cancellationToken).ConfigureAwait(false);
        }

        ReceivedResponse<QueryApiResultBody> received;
        using (response)
        {
            received = await ReadAsync<QueryApiResultBody>(request, response, cancellationToken).ConfigureAwait(false);
        }

        if (received.Failure is not null && IsRequestFailure(received))
        {
            throw received.Failure;
        }

        return new QueryApiQueryResult(
            received.Body ?? throw UnparseableResponse(received.Json),
            received.Headers,
            received.Failure);
    }

    private bool IsRequestFailure(ReceivedResponse<QueryApiResultBody> received)
    {
        return received.Body is null || received.Status == HttpStatusCode.Unauthorized;
    }

    private async Task<QueryApiStreamedResult> StreamAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        try
        {
            var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return new QueryApiStreamedResult(new QueryApiEventStream(body, _eventParser), response.Headers);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private async Task<ReceivedResponse<TBody>> SendAndReadAsync<TBody>(
        QueryApiRequest request,
        CancellationToken cancellationToken)
        where TBody : QueryApiResponse, new()
    {
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        return await ReadAsync<TBody>(request, response, cancellationToken).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendAsync(QueryApiRequest request, CancellationToken cancellationToken)
    {
        await _serverDiscovery.EnsureDiscoveredAsync(cancellationToken).ConfigureAwait(false);
        return await _httpTransport.SendAsync(request.Message, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ReceivedResponse<TBody>> ReadAsync<TBody>(
        QueryApiRequest request,
        HttpResponseMessage response,
        CancellationToken cancellationToken)
        where TBody : QueryApiResponse, new()
    {
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var body = IsJsonl(response)
            ? ReadErrorEvent<TBody>(json)
            : await TryDeserializeAsync<TBody>(json, cancellationToken).ConfigureAwait(false);
        var failure = _failureReader.Read(response, json, body?.Errors);
        if (failure is SecurityException security)
        {
            await _securityExceptionNotifier.NotifyAsync(request.AuthToken, security, cancellationToken).ConfigureAwait(false);
        }

        return new ReceivedResponse<TBody>(body, response.Headers, json, failure, response.StatusCode);
    }

    private bool IsJsonl(HttpResponseMessage response)
    {
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        return mediaType?.EndsWith("+jsonl", StringComparison.OrdinalIgnoreCase) == true;
    }

    private TBody? ReadErrorEvent<TBody>(string json)
        where TBody : QueryApiResponse, new()
    {
        var line = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(json));
        return _eventParser.Parse(line) is QueryApiErrorEvent error ? new TBody { Errors = error.Errors } : null;
    }

    private ProtocolException UnparseableResponse(string json)
    {
        return new ProtocolException($"Unable to parse the Query API response: {json}");
    }

    private async Task<TBody?> TryDeserializeAsync<TBody>(string json, CancellationToken cancellationToken)
    {
        try
        {
            return await _jsonDeserializer.DeserializeAsync<TBody>(json, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    internal record ErrorsOnlyBody : QueryApiResponse;

    private record ReceivedResponse<TBody>(
        TBody? Body,
        HttpResponseHeaders Headers,
        string Json,
        Neo4jException? Failure,
        HttpStatusCode Status)
        where TBody : QueryApiResponse;
}

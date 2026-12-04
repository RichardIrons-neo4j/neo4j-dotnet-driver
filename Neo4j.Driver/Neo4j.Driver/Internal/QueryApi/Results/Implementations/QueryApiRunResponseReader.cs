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
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Neo4j.Driver.Internal.Result;

namespace Neo4j.Driver.Internal.QueryApi;

internal class QueryApiRunResponseReader : IQueryApiRunResponseReader
{
    private readonly IQueryApiResultCursorBuilder _bufferedCursorBuilder;
    private readonly IQueryApiDatabase _database;
    private readonly IQueryApiFailureReader _failureReader;
    private readonly IJsonValueDecoder _jsonValueDecoder;
    private readonly IQueryApiResultSummaryFactory _summaryFactory;

    public QueryApiRunResponseReader(
        IQueryApiResultCursorBuilder bufferedCursorBuilder,
        IJsonValueDecoder jsonValueDecoder,
        IQueryApiResultSummaryFactory summaryFactory,
        IQueryApiFailureReader failureReader,
        IQueryApiDatabase database)
    {
        _bufferedCursorBuilder = bufferedCursorBuilder;
        _jsonValueDecoder = jsonValueDecoder;
        _summaryFactory = summaryFactory;
        _failureReader = failureReader;
        _database = database;
    }

    public async Task<IBufferableResultCursor> ReadAsync(
        QueryApiQueryResponse response,
        Query query,
        QueryApiStreamCallbacks callbacks,
        CancellationToken cancellationToken = default)
    {
        switch (response)
        {
            case QueryApiQueryResult buffered:
                return await ReadBufferedAsync(buffered, query, callbacks).ConfigureAwait(false);

            case QueryApiStreamedResult streamed:
                return await ReadStreamedAsync(streamed.Events, query, callbacks, cancellationToken).ConfigureAwait(false);

            default:
                throw new ArgumentOutOfRangeException(nameof(response), response.GetType().Name, null);
        }
    }

    private async Task<IBufferableResultCursor> ReadBufferedAsync(
        QueryApiQueryResult result,
        Query query,
        QueryApiStreamCallbacks callbacks)
    {
        if (result.Failure is null)
        {
            await callbacks.OnSummaryAsync(result.Body).ConfigureAwait(false);
            return _bufferedCursorBuilder.Build(result.Body, null, query);
        }

        var pendingError = new ResponsePipelineError(result.Failure);
        callbacks.OnFailure(pendingError);
        return _bufferedCursorBuilder.Build(result.Body, pendingError, query);
    }

    private async Task<IBufferableResultCursor> ReadStreamedAsync(
        IQueryApiEventStream events,
        Query query,
        QueryApiStreamCallbacks callbacks,
        CancellationToken cancellationToken)
    {
        var first = await ReadFirstEventAsync(events, cancellationToken).ConfigureAwait(false);
        switch (first)
        {
            case QueryApiHeaderEvent header:
                var keys = header.Fields ?? [];
                return new QueryApiStreamingResultCursor(events, keys, Handlers(keys, query, callbacks));

            case QueryApiErrorEvent error:
                await events.DisposeAsync().ConfigureAwait(false);
                var pendingError = Fail(error.Errors, callbacks);
                return _bufferedCursorBuilder.Build(new QueryApiResultBody(), pendingError, query);

            case QueryApiEndEvent:
                await events.DisposeAsync().ConfigureAwait(false);
                throw new ServiceUnavailableException("The Query API stream ended before its header.");

            default:
                await events.DisposeAsync().ConfigureAwait(false);
                throw new ProtocolException($"Expected a Query API header, but the stream began with {first.GetType().Name}.");
        }
    }

    private async Task<QueryApiEvent> ReadFirstEventAsync(IQueryApiEventStream events, CancellationToken cancellationToken)
    {
        try
        {
            return await events.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await events.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private QueryApiStreamHandlers Handlers(string[] keys, Query query, QueryApiStreamCallbacks callbacks)
    {
        var lookup = new Dictionary<string, int>(keys.Length, StringComparer.Ordinal);
        var invariantLookup = new Dictionary<string, int>(keys.Length, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < keys.Length; i++)
        {
            lookup[keys[i]] = i;
            invariantLookup[keys[i]] = i;
        }

        return new QueryApiStreamHandlers(
            values => DecodeRecord(lookup, invariantLookup, values),
            callbacks.OnSummaryAsync,
            errors => Fail(errors, callbacks),
            body => _summaryFactory.Create(query, _database.GetName(), body));
    }

    private IRecord DecodeRecord(
        Dictionary<string, int> lookup,
        Dictionary<string, int> invariantLookup,
        JsonElement[] values)
    {
        return new Record(lookup, invariantLookup, values.Select(_jsonValueDecoder.Decode).ToArray()!);
    }

    private IResponsePipelineError Fail(QueryApiErrorBody[] errors, QueryApiStreamCallbacks callbacks)
    {
        var pendingError = new ResponsePipelineError(_failureReader.ReadErrors(errors));
        callbacks.OnFailure(pendingError);
        return pendingError;
    }
}

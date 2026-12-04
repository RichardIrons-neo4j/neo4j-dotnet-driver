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
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Neo4j.Driver.Internal.Result;

namespace Neo4j.Driver.Internal.QueryApi;

internal class QueryApiStreamingResultCursor : IBufferableResultCursor, IAsyncEnumerator<IRecord>
{
    private readonly Queue<JsonElement[]> _bufferedRows = new();
    private readonly IQueryApiEventStream _events;
    private readonly QueryApiStreamHandlers _handlers;
    private readonly string[] _keys;
    private readonly SemaphoreSlim _streamLock = new(1, 1);

    private bool _atEnd;
    private IRecord? _current;
    private IResponsePipelineError? _error;
    private bool _isConsumed;
    private IRecord? _peeked;
    private bool _streamDone;
    private IResultSummary? _summary;

    public QueryApiStreamingResultCursor(
        IQueryApiEventStream events,
        string[] keys,
        QueryApiStreamHandlers handlers)
    {
        _events = events;
        _keys = keys;
        _handlers = handlers;
    }

    public IRecord Current
    {
        get
        {
            AssertNotConsumed();
            if (!_atEnd && _current is null && _peeked is null)
            {
                throw new InvalidOperationException("Tried to access Current without calling FetchAsync.");
            }

            return _current!;
        }
    }

    public bool IsOpen => !_isConsumed && !_streamDone;

    public async ValueTask<bool> MoveNextAsync()
    {
        AssertNotConsumed();
        if (_peeked is not null)
        {
            _current = _peeked;
            _peeked = null;
            return true;
        }

        _current = await NextRecordAsync().ConfigureAwait(false);
        return _current is not null;
    }

    public ValueTask DisposeAsync()
    {
        return default;
    }

    public Task<string[]> KeysAsync()
    {
        return Task.FromResult(_keys);
    }

    public Task<bool> FetchAsync()
    {
        return MoveNextAsync().AsTask();
    }

    public async Task<IRecord> PeekAsync()
    {
        AssertNotConsumed();
        _peeked ??= await NextRecordAsync().ConfigureAwait(false);
        return _peeked!;
    }

    public async Task<IResultSummary> ConsumeAsync()
    {
        _isConsumed = true;
        _peeked = null;
        await _streamLock.WaitAsync().ConfigureAwait(false);
        try
        {
            _bufferedRows.Clear();
            while (!_streamDone)
            {
                await ReadRowFromStreamAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _streamLock.Release();
        }

        _error?.EnsureThrown();
        return _summary!;
    }

    public async Task BufferAsync()
    {
        await _streamLock.WaitAsync().ConfigureAwait(false);
        try
        {
            while (!_streamDone)
            {
                var row = await ReadRowFromStreamAsync().ConfigureAwait(false);
                if (row is not null)
                {
                    _bufferedRows.Enqueue(row);
                }
            }
        }
        finally
        {
            _streamLock.Release();
        }
    }

    public IAsyncEnumerator<IRecord> GetAsyncEnumerator(CancellationToken cancellationToken = default)
    {
        return new CursorEnumerator(this, cancellationToken);
    }

    private async Task<IRecord?> NextRecordAsync()
    {
        var row = await NextRowAsync().ConfigureAwait(false);
        if (row is not null)
        {
            return _handlers.DecodeRecord(row);
        }

        _atEnd = true;
        _error?.EnsureThrown();
        return null;
    }

    private async ValueTask<JsonElement[]?> NextRowAsync()
    {
        await _streamLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_bufferedRows.TryDequeue(out var row))
            {
                return row;
            }

            return _streamDone ? null : await ReadRowFromStreamAsync().ConfigureAwait(false);
        }
        finally
        {
            _streamLock.Release();
        }
    }

    private async ValueTask<JsonElement[]?> ReadRowFromStreamAsync()
    {
        var next = await _events.ReadAsync().ConfigureAwait(false);
        switch (next)
        {
            case QueryApiRecordEvent record:
                return record.Values;

            case QueryApiSummaryEvent summary:
                await CloseStreamAsync().ConfigureAwait(false);
                await _handlers.OnSummaryAsync(summary.Body).ConfigureAwait(false);
                _summary = _handlers.CreateSummary(summary.Body);
                return null;

            case QueryApiErrorEvent error:
                await CloseStreamAsync().ConfigureAwait(false);
                _error = _handlers.OnError(error.Errors);
                _summary = _handlers.CreateSummary(new QueryApiResultBody());
                return null;

            case QueryApiEndEvent:
                await CloseStreamAsync().ConfigureAwait(false);
                _error = new ResponsePipelineError(
                    new ServiceUnavailableException("The Query API stream ended before its summary."));
                _summary = _handlers.CreateSummary(new QueryApiResultBody());
                return null;

            default:
                throw new ProtocolException($"Unexpected Query API event {next.GetType().Name} in a result stream.");
        }
    }

    private async ValueTask CloseStreamAsync()
    {
        _streamDone = true;
        await _events.DisposeAsync().ConfigureAwait(false);
    }

    private void AssertNotConsumed()
    {
        if (_isConsumed)
        {
            throw ErrorExtensions.NewResultConsumedException();
        }
    }
}

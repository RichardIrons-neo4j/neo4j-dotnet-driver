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

using System.Threading;
using System.Threading.Tasks;

namespace Neo4j.Driver.Internal.QueryApi;

internal class QueryApiTransactionRunner : ITransactionRunner
{
    private readonly IQueryApiClient _client;
    private readonly IQueryApiRunResponseReader _responseReader;
    private readonly ITransactionLifecycle _lifecycle;
    private readonly ILogger _logger;
    private readonly IQueryApiUrlBuilder _urlBuilder;
    private readonly IQueryApiRequestBuilder _requestBuilder;
    private readonly IQueryApiTransactionContextTracker _txContextTracker;
    private Task _previousRun = Task.CompletedTask;
    private IBufferableResultCursor? _previousCursor;

    public QueryApiTransactionRunner(
        IQueryApiRequestBuilder requestBuilder,
        IQueryApiClient client,
        IQueryApiRunResponseReader responseReader,
        IQueryApiTransactionContextTracker txContextTracker,
        ITransactionLifecycle lifecycle,
        IQueryApiUrlBuilder urlBuilder,
        ILogger logger)
    {
        _requestBuilder = requestBuilder;
        _client = client;
        _responseReader = responseReader;
        _txContextTracker = txContextTracker;
        _lifecycle = lifecycle;
        _urlBuilder = urlBuilder;
        _logger = logger;
    }

    public async Task<IResultCursor> RunAsync(Query query, CancellationToken cancellationToken = default)
    {
        var thisRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var previousRun = Interlocked.Exchange(ref _previousRun, thisRun.Task);
        try
        {
            await previousRun.ConfigureAwait(false);
            await BufferPreviousResultAsync().ConfigureAwait(false);
            _lifecycle.EnsureCanRun();
            _previousCursor = await SendAsync(query, cancellationToken).ConfigureAwait(false);
            return _previousCursor;
        }
        finally
        {
            thisRun.SetResult();
        }
    }

    private async Task BufferPreviousResultAsync()
    {
        if (_previousCursor is not null)
        {
            await _previousCursor.BufferAsync().ConfigureAwait(false);
        }
    }

    private async Task<IBufferableResultCursor> SendAsync(Query query, CancellationToken cancellationToken)
    {
        var txId = _txContextTracker.GetContext().TxId;
        _logger.LogDebug("Running query in tx {txId}: {query}", txId, query.Text);

        using var request = await _requestBuilder
            .PostQueryAsync(_urlBuilder.TransactionPath(txId), new QueryApiRunRequest(query), cancellationToken)
            .ConfigureAwait(false);
        var response = await _client.ExecuteQueryAsync(request, cancellationToken).ConfigureAwait(false);

        var callbacks = new QueryApiStreamCallbacks(_ => Task.CompletedTask, _lifecycle.FailDeferred);
        return await _responseReader.ReadAsync(response, query, callbacks, cancellationToken).ConfigureAwait(false);
    }
}

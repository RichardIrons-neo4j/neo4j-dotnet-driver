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

internal class QueryApiAutoCommitRunner : IAutoCommitRunner
{
    private readonly ISessionBookmarks _sessionBookmarks;
    private readonly IQueryApiClient _client;
    private readonly IQueryApiRunResponseReader _responseReader;
    private readonly ILogger _logger;
    private readonly IQueryApiRequestBuilder _requestBuilder;
    private readonly ISessionContext _sessionContext;

    public QueryApiAutoCommitRunner(
        IQueryApiRequestBuilder requestBuilder,
        IQueryApiClient client,
        IQueryApiRunResponseReader responseReader,
        ISessionContext sessionContext,
        ISessionBookmarks sessionBookmarks,
        ILogger logger)
    {
        _requestBuilder = requestBuilder;
        _client = client;
        _responseReader = responseReader;
        _sessionContext = sessionContext;
        _sessionBookmarks = sessionBookmarks;
        _logger = logger;
    }

    public async Task<IResultCursor> RunAsync(
        Query query,
        TransactionConfig config,
        CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("Auto-commit: {query}", query.Text);

        var bookmarks = await _sessionBookmarks.GetBookmarksToSendAsync(cancellationToken).ConfigureAwait(false);
        var requestBody = new QueryApiAutoCommitRequest(
            bookmarks,
            _sessionContext.ImpersonatedUser,
            _sessionContext.AccessMode,
            config,
            query);
        using var request = await _requestBuilder.PostQueryAsync("query/v2", requestBody, cancellationToken).ConfigureAwait(false);
        var response = await _client.ExecuteQueryAsync(request, cancellationToken).ConfigureAwait(false);

        var callbacks = new QueryApiStreamCallbacks(UpdateBookmarksAsync, _ => { });
        return await _responseReader.ReadAsync(response, query, callbacks, cancellationToken).ConfigureAwait(false);
    }

    private Task UpdateBookmarksAsync(QueryApiResultBody summary)
    {
        _logger.LogDebug("Auto-commit complete");
        return _sessionBookmarks.UpdateBookmarksAsync(summary.Bookmarks ?? []);
    }
}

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

using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Moq.AutoMock;
using Neo4j.Driver.Internal;
using Neo4j.Driver.Internal.MessageHandling;
using Neo4j.Driver.Internal.QueryApi;
using Neo4j.Driver.Tests.Internal.Core;
using Xunit;

namespace Neo4j.Driver.Tests.Internal.QueryApi;

/// <summary>
/// Running a query within an explicit transaction requires the transaction ID in the URL and, for Aura instances,
/// the <c>neo4j-cluster-affinity</c> header forwarded from BEGIN. Spec:
/// https://neo4j.com/docs/query-api/current/#query-api-run-query-in-transaction
/// </summary>
public class QueryApiTransactionRunnerTests
{
    private const string TxId = "tx-1";

    private readonly AutoMocker _autoMocker = AutoMocker.ForTesting<QueryApiTransactionRunner>();

    public QueryApiTransactionRunnerTests()
    {
        _autoMocker.GetMock<IQueryApiTransactionContextTracker>()
            .Setup(x => x.GetContext())
            .Returns(new QueryApiTransactionContext(TxId, null, AuthTokens.None));
        _autoMocker.GetMock<IQueryApiUrlBuilder>()
            .Setup(x => x.TransactionPath(TxId))
            .Returns($"query/v2/tx/{TxId}");
    }

    private QueryApiQueryResult SetupChain()
    {
        var request = new QueryApiRequest(new HttpRequestMessage(), AuthTokens.None);
        var response = Response();

        _autoMocker.GetMock<IQueryApiRequestBuilder>()
            .Setup(x => x.PostQueryAsync($"query/v2/tx/{TxId}", It.IsAny<IQueryApiRequestBody>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(request);

        _autoMocker.GetMock<IQueryApiClient>()
            .Setup(x => x.ExecuteQueryAsync(request, It.IsAny<CancellationToken>()))
            .ReturnsAsync(response);

        return response;
    }

    private void UseTheRealReader()
    {
        _autoMocker.GetMock<IQueryApiResultCursorBuilder>()
            .Setup(x => x.Build(It.IsAny<QueryApiResultBody>(), It.IsAny<IResponsePipelineError?>(), It.IsAny<Query>()))
            .Returns(Mock.Of<IResultCursor>());
        _autoMocker.Use<IQueryApiRunResponseReader>(_autoMocker.CreateInstance<QueryApiRunResponseReader>());
    }

    private static QueryApiQueryResult Response(Neo4jException? failure = null)
    {
        return new QueryApiQueryResult(new QueryApiResultBody(), new HttpResponseMessage().Headers, failure);
    }

    private void SetupRun(string statement, Task<QueryApiQueryResponse> response, List<string> sent)
    {
        var request = new QueryApiRequest(new HttpRequestMessage(), AuthTokens.None);

        _autoMocker.GetMock<IQueryApiRequestBuilder>()
            .Setup(x => x.PostQueryAsync(
                $"query/v2/tx/{TxId}",
                It.Is<QueryApiRunRequest>(b => b.Statement == statement),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(request);

        _autoMocker.GetMock<IQueryApiClient>()
            .Setup(x => x.ExecuteQueryAsync(request, It.IsAny<CancellationToken>()))
            .Callback(() => sent.Add(statement))
            .Returns(response);
    }

    [Fact]
    public async Task RunAsync_DoesNotSendARun_UntilThePreviousRunsResponseHasArrived()
    {
        var firstResponse = new TaskCompletionSource<QueryApiQueryResponse>();
        var sent = new List<string>();
        SetupRun("RETURN 1", firstResponse.Task, sent);
        SetupRun("RETURN 2", Task.FromResult<QueryApiQueryResponse>(Response()), sent);

        var subject = _autoMocker.CreateInstance<QueryApiTransactionRunner>();
        var first = subject.RunAsync(new Query("RETURN 1"), TestContext.Current.CancellationToken);
        var second = subject.RunAsync(new Query("RETURN 2"), TestContext.Current.CancellationToken);
        var sentBeforeFirstResponse = sent.ToList();
        firstResponse.SetResult(Response());
        await Task.WhenAll(first, second);

        sentBeforeFirstResponse.Should().Equal("RETURN 1");
        sent.Should().Equal("RETURN 1", "RETURN 2");
    }

    [Fact]
    public async Task RunAsync_QueuedBehindADeferredFailure_ThrowsItWithoutSending()
    {
        _autoMocker.Use<ITransactionLifecycle>(new TransactionLifecycle());
        UseTheRealReader();
        var failure = new ClientException("Neo.ClientError.Statement.ArithmeticError", "/ by zero");
        var firstResponse = new TaskCompletionSource<QueryApiQueryResponse>();
        var sent = new List<string>();
        SetupRun("RETURN 1/0", firstResponse.Task, sent);
        SetupRun("RETURN 2", Task.FromResult<QueryApiQueryResponse>(Response()), sent);

        var subject = _autoMocker.CreateInstance<QueryApiTransactionRunner>();
        var first = subject.RunAsync(new Query("RETURN 1/0"), TestContext.Current.CancellationToken);
        var second = subject.RunAsync(new Query("RETURN 2"), TestContext.Current.CancellationToken);
        firstResponse.SetResult(Response(failure));
        await first;
        var exception = await Record.ExceptionAsync(() => second);

        exception.Should().BeSameAs(failure);
        sent.Should().Equal("RETURN 1/0");
    }

    [Fact]
    public async Task RunAsync_QueuedBehindARunThatThrew_IsSentOnceThatRunHasFailed()
    {
        var firstResponse = new TaskCompletionSource<QueryApiQueryResponse>();
        var sent = new List<string>();
        SetupRun("RETURN 1", firstResponse.Task, sent);
        SetupRun("RETURN 2", Task.FromResult<QueryApiQueryResponse>(Response()), sent);

        var secondQuery = new Query("RETURN 2");
        var expectedCursor = new Mock<IResultCursor>().Object;
        _autoMocker.GetMock<IQueryApiRunResponseReader>()
            .Setup(x => x.ReadAsync(
                It.IsAny<QueryApiQueryResponse>(),
                secondQuery,
                It.IsAny<QueryApiStreamCallbacks>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedCursor);

        var subject = _autoMocker.CreateInstance<QueryApiTransactionRunner>();
        var first = subject.RunAsync(new Query("RETURN 1"), TestContext.Current.CancellationToken);
        var second = subject.RunAsync(secondQuery, TestContext.Current.CancellationToken);
        var sentBeforeFirstFailed = sent.ToList();
        firstResponse.SetException(new ServiceUnavailableException("Connection lost"));
        await Record.ExceptionAsync(() => first);
        var cursor = await second;

        sentBeforeFirstFailed.Should().Equal("RETURN 1");
        cursor.Should().BeSameAs(expectedCursor);
    }

    [Fact]
    public async Task RunAsync_ReturnsTheCursorTheReaderMakesFromTheResponse()
    {
        var response = SetupChain();
        var query = new Query("RETURN 42 AS x");
        var expectedCursor = Mock.Of<IResultCursor>();
        _autoMocker.GetMock<IQueryApiRunResponseReader>()
            .Setup(x => x.ReadAsync(response, query, It.IsAny<QueryApiStreamCallbacks>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedCursor);

        var subject = _autoMocker.CreateInstance<QueryApiTransactionRunner>();
        var cursor = await subject.RunAsync(query, TestContext.Current.CancellationToken);

        cursor.Should().BeSameAs(expectedCursor);
    }

    [Fact]
    public async Task RunAsync_Throws_WhenExecuteAsyncThrows()
    {
        var request = new QueryApiRequest(new HttpRequestMessage(), AuthTokens.None);

        _autoMocker.GetMock<IQueryApiRequestBuilder>()
            .Setup(x => x.PostQueryAsync($"query/v2/tx/{TxId}", It.IsAny<IQueryApiRequestBody>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(request);

        _autoMocker.GetMock<IQueryApiClient>()
            .Setup(x => x.ExecuteQueryAsync(request, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ServiceUnavailableException("HTTP 503"));

        var subject = _autoMocker.CreateInstance<QueryApiTransactionRunner>();
        var act = () => subject.RunAsync(new Query("RETURN 1"), TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ServiceUnavailableException>();
    }

    [Fact]
    public async Task RunAsync_FailsTheTransactionDeferred_WithTheFailureTheReaderReports()
    {
        SetupChain();
        QueryApiStreamCallbacks? callbacks = null;
        _autoMocker.GetMock<IQueryApiRunResponseReader>()
            .Setup(x => x.ReadAsync(
                It.IsAny<QueryApiQueryResponse>(),
                It.IsAny<Query>(),
                It.IsAny<QueryApiStreamCallbacks>(),
                It.IsAny<CancellationToken>()))
            .Callback<QueryApiQueryResponse, Query, QueryApiStreamCallbacks, CancellationToken>(
                (_, _, captured, _) => callbacks = captured)
            .ReturnsAsync(Mock.Of<IResultCursor>());
        var failure = new ResponsePipelineError(new ClientException("Neo.ClientError.Statement.ArithmeticError", "/ by zero"));
        var subject = _autoMocker.CreateInstance<QueryApiTransactionRunner>();

        await subject.RunAsync(new Query("RETURN 1/0 AS n"), TestContext.Current.CancellationToken);
        callbacks!.OnFailure(failure);

        _autoMocker.GetMock<ITransactionLifecycle>().Verify(x => x.FailDeferred(failure), Times.Once);
    }
}

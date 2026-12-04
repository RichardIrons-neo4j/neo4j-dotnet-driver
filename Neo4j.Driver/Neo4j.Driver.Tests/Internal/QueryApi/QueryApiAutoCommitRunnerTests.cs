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
using System.Net.Http;
using System.Text.Json;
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

public class QueryApiAutoCommitRunnerTests
{
    private readonly AutoMocker _autoMocker = AutoMocker.ForTesting<QueryApiAutoCommitRunner>();
    private readonly SessionBookmarks _sessionBookmarks = new(SessionConfig.Builder.Build());

    public QueryApiAutoCommitRunnerTests()
    {
        _autoMocker.Use<ISessionBookmarks>(_sessionBookmarks);
    }

    private QueryApiQueryResult SetupChain()
    {
        var request = new QueryApiRequest(new HttpRequestMessage(), AuthTokens.None);
        var response = new QueryApiQueryResult(new QueryApiResultBody(), new HttpResponseMessage().Headers, null);

        _autoMocker.GetMock<IQueryApiRequestBuilder>()
            .Setup(x => x.PostQueryAsync(
                It.IsAny<string>(),
                It.IsAny<IQueryApiRequestBody>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(request);

        _autoMocker.GetMock<IQueryApiClient>()
            .Setup(x => x.ExecuteQueryAsync(request, It.IsAny<CancellationToken>()))
            .ReturnsAsync(response);

        return response;
    }

    private Func<QueryApiStreamCallbacks?> CaptureCallbacks()
    {
        QueryApiStreamCallbacks? captured = null;
        _autoMocker.GetMock<IQueryApiRunResponseReader>()
            .Setup(x => x.ReadAsync(
                It.IsAny<QueryApiQueryResponse>(),
                It.IsAny<Query>(),
                It.IsAny<QueryApiStreamCallbacks>(),
                It.IsAny<CancellationToken>()))
            .Callback<QueryApiQueryResponse, Query, QueryApiStreamCallbacks, CancellationToken>(
                (_, _, callbacks, _) => captured = callbacks)
            .ReturnsAsync(Mock.Of<IBufferableResultCursor>());
        return () => captured;
    }

    [Fact]
    public async Task RunAsync_ReturnsTheCursorTheReaderMakesFromTheResponse()
    {
        var response = SetupChain();
        var query = new Query("MATCH (n) RETURN n.name, n.age");
        var expectedCursor = Mock.Of<IBufferableResultCursor>();
        _autoMocker.GetMock<IQueryApiRunResponseReader>()
            .Setup(x => x.ReadAsync(response, query, It.IsAny<QueryApiStreamCallbacks>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(expectedCursor);

        var subject = _autoMocker.CreateInstance<QueryApiAutoCommitRunner>();
        var cursor = await subject.RunAsync(query, TransactionConfig.Default, TestContext.Current.CancellationToken);

        cursor.Should().BeSameAs(expectedCursor);
    }

    [Fact]
    public async Task RunAsync_UpdatesSessionBookmarks_WhenTheSummaryArrives_NotBefore()
    {
        await _sessionBookmarks.UpdateBookmarksAsync(["neo4j:bookmark:v1:tx54"]);
        SetupChain();
        var callbacks = CaptureCallbacks();
        var subject = _autoMocker.CreateInstance<QueryApiAutoCommitRunner>();

        await subject.RunAsync(new Query("RETURN 1"), TransactionConfig.Default, TestContext.Current.CancellationToken);
        var beforeSummary = _sessionBookmarks.GetCurrentBookmarks()!.Values.ToList();
        await callbacks()!.OnSummaryAsync(new QueryApiResultBody { Bookmarks = ["neo4j:bookmark:v1:tx55"] });

        beforeSummary.Should().Equal("neo4j:bookmark:v1:tx54");
        _sessionBookmarks.GetCurrentBookmarks()!.Values.Should().Equal("neo4j:bookmark:v1:tx55");
    }

    [Fact]
    public async Task RunAsync_KeepsTheSessionsBookmarks_WhenTheRunFails()
    {
        await _sessionBookmarks.UpdateBookmarksAsync(["neo4j:bookmark:v1:tx54"]);
        SetupChain();
        var callbacks = CaptureCallbacks();
        var subject = _autoMocker.CreateInstance<QueryApiAutoCommitRunner>();

        await subject.RunAsync(new Query("Invalid"), TransactionConfig.Default, TestContext.Current.CancellationToken);
        callbacks()!.OnFailure(new ResponsePipelineError(new ClientException("Neo.ClientError.Statement.SyntaxError", "Invalid input")));

        _sessionBookmarks.GetCurrentBookmarks()!.Values.Should().Equal("neo4j:bookmark:v1:tx54");
    }
    [Fact]
    public async Task RunAsync_IncludesCurrentBookmarks_FromTracker_InRequest()
    {
        // Spec: current session bookmarks must be forwarded in the request for causal consistency
        await _sessionBookmarks.UpdateBookmarksAsync(["existing-bookmark"]);

        object? capturedBody = null;
        var request = new QueryApiRequest(new HttpRequestMessage(), AuthTokens.None);
        _autoMocker.GetMock<IQueryApiRequestBuilder>()
            .Setup(x => x.PostQueryAsync(
                It.IsAny<string>(),
                It.IsAny<IQueryApiRequestBody>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, IQueryApiRequestBody, CancellationToken>((_, body, _) => capturedBody = body)
            .ReturnsAsync(request);

        _autoMocker.GetMock<IQueryApiClient>()
            .Setup(x => x.ExecuteQueryAsync(request, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new QueryApiQueryResult(new QueryApiResultBody(), new HttpResponseMessage().Headers, null));

        var subject = _autoMocker.CreateInstance<QueryApiAutoCommitRunner>();
        await subject.RunAsync(new Query("RETURN 1"), TransactionConfig.Default, TestContext.Current.CancellationToken);

        var body = capturedBody.Should().BeOfType<QueryApiAutoCommitRequest>().Subject;
        body.Bookmarks.Should().Equal("existing-bookmark");
    }

    [Fact]
    public async Task RunAsync_Throws_WhenExecuteAsyncThrows()
    {
        var request = new QueryApiRequest(new HttpRequestMessage(), AuthTokens.None);

        _autoMocker.GetMock<IQueryApiRequestBuilder>()
            .Setup(x => x.PostQueryAsync(
                It.IsAny<string>(),
                It.IsAny<IQueryApiRequestBody>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(request);

        _autoMocker.GetMock<IQueryApiClient>()
            .Setup(x => x.ExecuteQueryAsync(request, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ServiceUnavailableException("HTTP 503"));

        var subject = _autoMocker.CreateInstance<QueryApiAutoCommitRunner>();
        var act = () => subject.RunAsync(new Query("RETURN 1"), TransactionConfig.Default, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ServiceUnavailableException>();
    }

    [Fact]
    public async Task RunAsync_RequestBody_IncludesImpersonatedUserAndAccessMode_FromSessionContext()
    {
        _autoMocker.GetMock<ISessionContext>()
            .Setup(x => x.ImpersonatedUser)
            .Returns("banana_bob");

        _autoMocker.GetMock<ISessionContext>()
            .Setup(x => x.AccessMode)
            .Returns(AccessMode.Read);

        var request = new QueryApiRequest(new HttpRequestMessage(), AuthTokens.None);
        object? capturedBody = null;

        _autoMocker.GetMock<IQueryApiRequestBuilder>()
            .Setup(x => x.PostQueryAsync(
                It.IsAny<string>(),
                It.IsAny<IQueryApiRequestBody>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, IQueryApiRequestBody, CancellationToken>((_, body, _) => capturedBody = body)
            .ReturnsAsync(request);

        _autoMocker.GetMock<IQueryApiClient>()
            .Setup(x => x.ExecuteQueryAsync(request, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new QueryApiQueryResult(new QueryApiResultBody(), new HttpResponseMessage().Headers, null));

        var subject = _autoMocker.CreateInstance<QueryApiAutoCommitRunner>();
        await subject.RunAsync(new Query("RETURN 1"), TransactionConfig.Default, TestContext.Current.CancellationToken);

        var body = capturedBody.Should().BeOfType<QueryApiAutoCommitRequest>().Subject;
        body.ImpersonatedUser.Should().Be("banana_bob");
        body.AccessMode.Should().Be("Read");
    }
}

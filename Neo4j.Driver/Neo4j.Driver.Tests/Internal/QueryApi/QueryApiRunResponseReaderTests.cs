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
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Moq.AutoMock;
using Neo4j.Driver.Internal;
using Neo4j.Driver.Internal.QueryApi;
using Neo4j.Driver.Tests.Internal.Core;
using Xunit;

namespace Neo4j.Driver.Tests.Internal.QueryApi;

public class QueryApiRunResponseReaderTests
{
    private static readonly Query AnyQuery = new("RETURN 1");

    private readonly AutoMocker _autoMocker = AutoMocker.ForTesting<QueryApiRunResponseReader>();
    private readonly List<IResponsePipelineError> _failures = [];
    private readonly HttpResponseHeaders _headers = new HttpResponseMessage().Headers;
    private readonly List<QueryApiResultBody> _summaries = [];

    public QueryApiRunResponseReaderTests()
    {
        _autoMocker.Use<IJsonValueDecoder>(new JsonValueDecoder([]));
        _autoMocker.GetMock<IQueryApiDatabase>().Setup(x => x.GetName()).Returns("neo4j");
    }

    [Fact]
    public async Task ABufferedSuccess_IsReportedToOnSummary_AndBuildsTheBufferedCursor()
    {
        var body = new QueryApiResultBody { Bookmarks = ["bm"] };
        var cursor = Mock.Of<IBufferableResultCursor>();
        _autoMocker.GetMock<IQueryApiResultCursorBuilder>().Setup(x => x.Build(body, null, AnyQuery)).Returns(cursor);
        var subject = _autoMocker.CreateInstance<QueryApiRunResponseReader>();

        var result = await subject.ReadAsync(new QueryApiQueryResult(body, _headers, null), AnyQuery, Callbacks());

        result.Should().BeSameAs(cursor);
        _summaries.Should().ContainSingle().Which.Should().BeSameAs(body);
        _failures.Should().BeEmpty();
    }

    [Fact]
    public async Task ABufferedFailure_GivesOnFailureAndTheBufferedCursorTheSamePendingError()
    {
        var body = new QueryApiResultBody();
        var failure = new ClientException("Neo.ClientError.Statement.SyntaxError", "Invalid input");
        IResponsePipelineError? builtWith = null;
        _autoMocker.GetMock<IQueryApiResultCursorBuilder>()
            .Setup(x => x.Build(body, It.IsAny<IResponsePipelineError?>(), AnyQuery))
            .Callback<QueryApiResultBody, IResponsePipelineError?, Query>((_, error, _) => builtWith = error)
            .Returns(Mock.Of<IBufferableResultCursor>());
        var subject = _autoMocker.CreateInstance<QueryApiRunResponseReader>();

        await subject.ReadAsync(new QueryApiQueryResult(body, _headers, failure), AnyQuery, Callbacks());

        _failures.Should().ContainSingle().Which.Exception.Should().BeSameAs(failure);
        builtWith.Should().BeSameAs(_failures[0]);
        _summaries.Should().BeEmpty();
    }

    [Fact]
    public async Task AStream_ReturnsACursorWhoseKeysAreTheHeadersFields()
    {
        var subject = _autoMocker.CreateInstance<QueryApiRunResponseReader>();

        var cursor = await subject.ReadAsync(Streamed(Header("n", "s"), Summary()), AnyQuery, Callbacks());
        var keys = await cursor.KeysAsync();

        keys.Should().Equal("n", "s");
    }

    [Fact]
    public async Task AStream_ReturnsAtTheHeader_WithoutReadingFurther()
    {
        var subject = _autoMocker.CreateInstance<QueryApiRunResponseReader>();
        var events = new FakeQueryApiEventStream(Header("n")) { HangsWhenExhausted = true };

        var cursor = await subject
            .ReadAsync(new QueryApiStreamedResult(events, _headers), AnyQuery, Callbacks())
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        cursor.IsOpen.Should().BeTrue();
    }

    [Fact]
    public async Task AStream_DecodesEachRecordByFieldName()
    {
        var subject = _autoMocker.CreateInstance<QueryApiRunResponseReader>();
        var row = new QueryApiRecordEvent([JsonSerializer.SerializeToElement(1), JsonSerializer.SerializeToElement("a")]);

        var cursor = await subject.ReadAsync(Streamed(Header("n", "s"), row, Summary()), AnyQuery, Callbacks());
        await cursor.FetchAsync();

        cursor.Current["n"].Should().Be(1L);
        cursor.Current["s"].Should().Be("a");
    }

    [Fact]
    public async Task AStream_ReportsItsSummaryToOnSummary_AndConsumeReturnsTheFactorysSummary()
    {
        var body = new QueryApiResultBody { Bookmarks = ["bm"] };
        var summary = Mock.Of<IResultSummary>();
        _autoMocker.GetMock<IQueryApiResultSummaryFactory>().Setup(x => x.Create(AnyQuery, "neo4j", body)).Returns(summary);
        var subject = _autoMocker.CreateInstance<QueryApiRunResponseReader>();

        var cursor = await subject.ReadAsync(
            Streamed(Header("n"), new QueryApiSummaryEvent(body)),
            AnyQuery,
            Callbacks());
        var consumed = await cursor.ConsumeAsync();

        consumed.Should().BeSameAs(summary);
        _summaries.Should().ContainSingle().Which.Should().BeSameAs(body);
    }

    [Fact]
    public async Task AStream_ThrowsAMidStreamErrorFromFetch_AndReportsItToOnFailure()
    {
        QueryApiErrorBody[] errors = [new("Neo.ClientError.Statement.ArithmeticError", "/ by zero")];
        var failure = new ClientException("Neo.ClientError.Statement.ArithmeticError", "/ by zero");
        _autoMocker.GetMock<IQueryApiFailureReader>().Setup(x => x.ReadErrors(errors)).Returns(failure);
        var subject = _autoMocker.CreateInstance<QueryApiRunResponseReader>();

        var cursor = await subject.ReadAsync(
            Streamed(Header("n"), new QueryApiErrorEvent(errors)),
            AnyQuery,
            Callbacks());
        var act = () => cursor.FetchAsync();

        (await act.Should().ThrowAsync<ClientException>()).Which.Should().BeSameAs(failure);
        _failures.Should().ContainSingle().Which.Exception.Should().BeSameAs(failure);
    }

    [Fact]
    public async Task AStream_WithAnErrorBeforeTheHeader_BuildsTheBufferedCursorWithNoDataAndThePendingError()
    {
        QueryApiErrorBody[] errors = [new("Neo.ClientError.Statement.SyntaxError", "Invalid input")];
        var failure = new ClientException("Neo.ClientError.Statement.SyntaxError", "Invalid input");
        _autoMocker.GetMock<IQueryApiFailureReader>().Setup(x => x.ReadErrors(errors)).Returns(failure);
        var cursor = Mock.Of<IBufferableResultCursor>();
        IResponsePipelineError? builtWith = null;
        _autoMocker.GetMock<IQueryApiResultCursorBuilder>()
            .Setup(x => x.Build(It.Is<QueryApiResultBody>(b => b.Data == null), It.IsAny<IResponsePipelineError?>(), AnyQuery))
            .Callback<QueryApiResultBody, IResponsePipelineError?, Query>((_, error, _) => builtWith = error)
            .Returns(cursor);
        var events = new FakeQueryApiEventStream(new QueryApiErrorEvent(errors));
        var subject = _autoMocker.CreateInstance<QueryApiRunResponseReader>();

        var result = await subject.ReadAsync(new QueryApiStreamedResult(events, _headers), AnyQuery, Callbacks());

        result.Should().BeSameAs(cursor);
        builtWith!.Exception.Should().BeSameAs(failure);
        _failures.Should().ContainSingle().Which.Should().BeSameAs(builtWith);
        events.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task AStream_ThatEndsBeforeTheHeader_ThrowsServiceUnavailable()
    {
        var subject = _autoMocker.CreateInstance<QueryApiRunResponseReader>();

        var act = () => subject.ReadAsync(Streamed(), AnyQuery, Callbacks());

        await act.Should().ThrowAsync<ServiceUnavailableException>();
    }

    private QueryApiStreamCallbacks Callbacks()
    {
        return new QueryApiStreamCallbacks(
            body =>
            {
                _summaries.Add(body);
                return Task.CompletedTask;
            },
            _failures.Add);
    }

    private QueryApiStreamedResult Streamed(params QueryApiEvent[] events)
    {
        return new QueryApiStreamedResult(new FakeQueryApiEventStream(events), _headers);
    }

    private static QueryApiHeaderEvent Header(params string[] fields)
    {
        return new QueryApiHeaderEvent(fields);
    }

    private static QueryApiSummaryEvent Summary()
    {
        return new QueryApiSummaryEvent(new QueryApiResultBody());
    }
}

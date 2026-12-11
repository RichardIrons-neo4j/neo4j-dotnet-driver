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
using FluentAssertions;
using Moq;
using Neo4j.Driver.Internal;
using Neo4j.Driver.Internal.QueryApi;
using Xunit;
using DriverRecord = Neo4j.Driver.Internal.Result.Record;

namespace Neo4j.Driver.Tests.Internal.QueryApi;

public class QueryApiStreamingResultCursorTests
{
    private static readonly string[] Keys = ["name"];

    private readonly List<QueryApiErrorBody[]> _errors = [];
    private readonly IResultSummary _summary = Mock.Of<IResultSummary>();
    private readonly List<QueryApiResultBody> _summaryBodies = [];
    private int _decoded;

    [Fact]
    public async Task KeysAsync_ReturnsTheHeadersKeys()
    {
        var cursor = Cursor(new FakeQueryApiEventStream(Summary()));

        var keys = await cursor.KeysAsync();

        keys.Should().Equal("name");
    }

    [Fact]
    public async Task FetchAsync_ReturnsEachRecordInTurn_ThenFalse()
    {
        var cursor = Cursor(new FakeQueryApiEventStream(Row("Alice"), Row("Bob"), Summary()));

        var names = new List<object>();
        while (await cursor.FetchAsync())
        {
            names.Add(cursor.Current["name"]);
        }

        names.Should().Equal("Alice", "Bob");
    }

    [Fact]
    public async Task FetchAsync_ReturnsARecord_WithoutWaitingForTheRestOfTheStream()
    {
        var cursor = Cursor(new FakeQueryApiEventStream(Row("Alice")) { HangsWhenExhausted = true });

        var fetched = await cursor.FetchAsync().WaitAsync(TimeSpan.FromSeconds(5));

        fetched.Should().BeTrue();
        cursor.Current["name"].Should().Be("Alice");
    }

    [Fact]
    public void Current_ThrowsBeforeFetch()
    {
        var cursor = Cursor(new FakeQueryApiEventStream(Row("Alice"), Summary()));

        var act = () => cursor.Current;

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task OnSummary_IsNotCalled_BeforeTheSummaryIsRead()
    {
        var cursor = Cursor(new FakeQueryApiEventStream(Row("Alice"), Summary()));

        await cursor.FetchAsync();

        _summaryBodies.Should().BeEmpty();
    }

    [Fact]
    public async Task OnSummary_IsCalledOnce_WithTheSummaryBody_WhenFetchReachesIt()
    {
        var body = new QueryApiResultBody { Bookmarks = ["bm"] };
        var cursor = Cursor(new FakeQueryApiEventStream(Row("Alice"), new QueryApiSummaryEvent(body)));

        await cursor.FetchAsync();
        await cursor.FetchAsync();
        await cursor.FetchAsync();

        _summaryBodies.Should().ContainSingle().Which.Should().BeSameAs(body);
    }

    [Fact]
    public async Task ConsumeAsync_ReturnsTheSummaryCreatedFromTheSummaryBody()
    {
        var body = new QueryApiResultBody { Bookmarks = ["bm"] };
        var cursor = Cursor(new FakeQueryApiEventStream(new QueryApiSummaryEvent(body)));

        var summary = await cursor.ConsumeAsync();

        summary.Should().BeSameAs(_summary);
        _summaryBodies.Should().ContainSingle().Which.Should().BeSameAs(body);
    }

    [Fact]
    public async Task ConsumeAsync_ReadsToTheEnd_WithoutDecodingRecords_AndClosesTheStream()
    {
        var stream = new FakeQueryApiEventStream(Row("Alice"), Row("Bob"), Summary());
        var cursor = Cursor(stream);

        await cursor.ConsumeAsync();

        _decoded.Should().Be(0);
        _summaryBodies.Should().ContainSingle();
        stream.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task FetchAsync_ClosesTheStream_OnceTheSummaryIsRead()
    {
        var stream = new FakeQueryApiEventStream(Row("Alice"), Summary());
        var cursor = Cursor(stream);

        await cursor.FetchAsync();
        await cursor.FetchAsync();

        stream.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task FetchAsync_DeliversTheRecordsBeforeAnError_ThenThrowsIt()
    {
        var cursor = Cursor(new FakeQueryApiEventStream(Row("Alice"), Error("Neo.ClientError.Statement.ArithmeticError")));

        var first = await cursor.FetchAsync();
        var name = cursor.Current["name"];
        var act = () => cursor.FetchAsync();

        first.Should().BeTrue();
        name.Should().Be("Alice");
        (await act.Should().ThrowAsync<ClientException>()).Which.Code
            .Should().Be("Neo.ClientError.Statement.ArithmeticError");
        _errors.Should().ContainSingle();
        _summaryBodies.Should().BeEmpty();
    }

    [Fact]
    public async Task FetchAsync_ClosesTheStream_OnceAnErrorIsRead()
    {
        var stream = new FakeQueryApiEventStream(Error("Neo.ClientError.Statement.ArithmeticError"));
        var cursor = Cursor(stream);

        var act = () => cursor.FetchAsync();

        await act.Should().ThrowAsync<ClientException>();
        stream.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task ConsumeAsync_ThrowsTheError_WhenFetchHasNotThrownIt()
    {
        var cursor = Cursor(new FakeQueryApiEventStream(Row("Alice"), Error("Neo.ClientError.Statement.ArithmeticError")));

        var act = () => cursor.ConsumeAsync();

        await act.Should().ThrowAsync<ClientException>();
    }

    [Fact]
    public async Task ConsumeAsync_ReturnsASummary_WhenFetchHasAlreadyThrownTheError()
    {
        var cursor = Cursor(new FakeQueryApiEventStream(Error("Neo.ClientError.Statement.ArithmeticError")));
        var fetch = () => cursor.FetchAsync();
        await fetch.Should().ThrowAsync<ClientException>();

        var summary = await cursor.ConsumeAsync();

        summary.Should().BeSameAs(_summary);
        _errors.Should().ContainSingle();
    }

    [Fact]
    public async Task FetchAsync_ThrowsServiceUnavailable_WhenTheStreamEndsWithoutASummaryOrError()
    {
        var cursor = Cursor(new FakeQueryApiEventStream(Row("Alice")));

        await cursor.FetchAsync();
        var act = () => cursor.FetchAsync();

        await act.Should().ThrowAsync<ServiceUnavailableException>();
    }

    [Fact]
    public async Task PeekAsync_ReturnsTheNextRecord_WithoutAdvancing()
    {
        var cursor = Cursor(new FakeQueryApiEventStream(Row("Alice"), Row("Bob"), Summary()));

        var peeked = await cursor.PeekAsync();
        var peekedAgain = await cursor.PeekAsync();
        await cursor.FetchAsync();

        peeked["name"].Should().Be("Alice");
        peekedAgain.Should().BeSameAs(peeked);
        cursor.Current.Should().BeSameAs(peeked);
    }

    [Fact]
    public async Task PeekAsync_ReturnsNull_AtTheEnd()
    {
        var cursor = Cursor(new FakeQueryApiEventStream(Summary()));

        var peeked = await cursor.PeekAsync();

        peeked.Should().BeNull();
    }

    [Fact]
    public void IsOpen_IsTrue_BeforeTheStreamCompletes()
    {
        var cursor = Cursor(new FakeQueryApiEventStream(Row("Alice"), Summary()));

        cursor.IsOpen.Should().BeTrue();
    }

    [Fact]
    public async Task IsOpen_IsFalse_OnceFetchHasReadTheSummary()
    {
        var cursor = Cursor(new FakeQueryApiEventStream(Row("Alice"), Summary()));

        await cursor.FetchAsync();
        await cursor.FetchAsync();

        cursor.IsOpen.Should().BeFalse();
    }

    [Fact]
    public async Task IsOpen_IsFalse_AfterConsume()
    {
        var cursor = Cursor(new FakeQueryApiEventStream(Row("Alice"), Summary()));

        await cursor.ConsumeAsync();

        cursor.IsOpen.Should().BeFalse();
    }

    [Fact]
    public async Task FetchAsync_ThrowsResultConsumed_AfterConsume()
    {
        var cursor = Cursor(new FakeQueryApiEventStream(Row("Alice"), Summary()));
        await cursor.ConsumeAsync();

        var act = () => cursor.FetchAsync();

        await act.Should().ThrowAsync<ResultConsumedException>();
    }

    [Fact]
    public async Task BufferAsync_ReadsTheRestOfTheStream_AndKeepsItsRecordsReadable()
    {
        var stream = new FakeQueryApiEventStream(Row("Alice"), Row("Bob"), Row("Carol"), Summary());
        var cursor = Cursor(stream);
        await cursor.FetchAsync();

        await cursor.BufferAsync();
        var names = new List<object>();
        while (await cursor.FetchAsync())
        {
            names.Add(cursor.Current["name"]);
        }

        stream.Disposed.Should().BeTrue();
        names.Should().Equal("Bob", "Carol");
    }

    [Fact]
    public async Task BufferAsync_WaitsForAFetchThatIsReadingTheStream()
    {
        var gate = new TaskCompletionSource();
        var stream = new FakeQueryApiEventStream(Row("Alice"), Row("Bob"), Summary()) { ReadsWaitFor = gate.Task };
        var cursor = Cursor(stream);

        var fetch = cursor.FetchAsync();
        var buffer = cursor.BufferAsync();
        gate.SetResult();
        await fetch;
        var first = cursor.Current["name"];
        await buffer;
        await cursor.FetchAsync();
        var second = cursor.Current["name"];

        first.Should().Be("Alice");
        second.Should().Be("Bob");
    }

    [Fact]
    public async Task ConsumeAsync_WaitsForABufferThatIsReadingTheStream()
    {
        var gate = new TaskCompletionSource();
        var stream = new FakeQueryApiEventStream(Row("Alice"), Row("Bob"), Summary()) { ReadsWaitFor = gate.Task };
        var cursor = Cursor(stream);

        var buffer = cursor.BufferAsync();
        var consume = cursor.ConsumeAsync();
        gate.SetResult();
        await buffer;
        var summary = await consume;

        summary.Should().BeSameAs(_summary);
    }

    [Fact]
    public async Task BufferAsync_CallsOnSummary()
    {
        var cursor = Cursor(new FakeQueryApiEventStream(Row("Alice"), Summary()));

        await cursor.BufferAsync();

        _summaryBodies.Should().ContainSingle();
    }

    [Fact]
    public async Task BufferAsync_ReportsAnError_ButLeavesItForFetchToThrow()
    {
        var cursor = Cursor(new FakeQueryApiEventStream(Row("Alice"), Error("Neo.ClientError.Statement.ArithmeticError")));

        await cursor.BufferAsync();
        var errorsAfterBuffering = _errors.Count;
        var first = await cursor.FetchAsync();
        var act = () => cursor.FetchAsync();

        errorsAfterBuffering.Should().Be(1);
        first.Should().BeTrue();
        await act.Should().ThrowAsync<ClientException>();
    }

    [Fact]
    public async Task AsyncEnumerable_YieldsEveryRecord()
    {
        var cursor = Cursor(new FakeQueryApiEventStream(Row("Alice"), Row("Bob"), Summary()));

        var names = new List<object>();
        await foreach (var record in cursor)
        {
            names.Add(record["name"]);
        }

        names.Should().Equal("Alice", "Bob");
    }

    private QueryApiStreamingResultCursor Cursor(IQueryApiEventStream stream)
    {
        var handlers = new QueryApiStreamHandlers(
            DecodeRecord,
            body =>
            {
                _summaryBodies.Add(body);
                return Task.CompletedTask;
            },
            errors =>
            {
                _errors.Add(errors);
                return new ResponsePipelineError(new ClientException(errors[^1].Code, errors[^1].Message));
            },
            _ => _summary);

        return new QueryApiStreamingResultCursor(stream, Keys, handlers);
    }

    private IRecord DecodeRecord(JsonElement[] values)
    {
        _decoded++;
        var lookup = new Dictionary<string, int>(StringComparer.Ordinal) { ["name"] = 0 };
        var invariantLookup = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["name"] = 0 };
        return new DriverRecord(lookup, invariantLookup, values.Select(object? (value) => value.GetString()).ToArray());
    }

    private static QueryApiRecordEvent Row(string name)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new[] { name }));
        return new QueryApiRecordEvent(document.RootElement.Clone().EnumerateArray().ToArray());
    }

    private static QueryApiSummaryEvent Summary()
    {
        return new QueryApiSummaryEvent(new QueryApiResultBody());
    }

    private static QueryApiErrorEvent Error(string code)
    {
        return new QueryApiErrorEvent([new QueryApiErrorBody(code, "it went wrong")]);
    }
}

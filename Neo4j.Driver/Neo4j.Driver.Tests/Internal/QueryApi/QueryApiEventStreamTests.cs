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
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Neo4j.Driver.Internal.QueryApi;
using Xunit;

namespace Neo4j.Driver.Tests.Internal.QueryApi;

public class QueryApiEventStreamTests
{
    private readonly IQueryApiEventParser _parser;

    public QueryApiEventStreamTests()
    {
        var parser = new Mock<IQueryApiEventParser>();
        parser
            .Setup(x => x.Parse(It.IsAny<ReadOnlySequence<byte>>()))
            .Returns((ReadOnlySequence<byte> line) => new QueryApiHeaderEvent([Encoding.UTF8.GetString(line)]));

        _parser = parser.Object;
    }

    [Fact]
    public async Task ReadAsync_ReturnsOneEventPerLine()
    {
        await using var subject = new QueryApiEventStream(Body("{\"a\":1}\n {\"b\":2}\n {\"c\":3}\n"), _parser);

        var result = await ReadLinesAsync(subject);

        result.Should().Equal("{\"a\":1}", " {\"b\":2}", " {\"c\":3}");
    }

    [Fact]
    public async Task ReadAsync_ReturnsTheLastLine_WhenItHasNoNewline()
    {
        await using var subject = new QueryApiEventStream(Body("{\"a\":1}\n{\"b\":2}"), _parser);

        var result = await ReadLinesAsync(subject);

        result.Should().Equal("{\"a\":1}", "{\"b\":2}");
    }

    [Fact]
    public async Task ReadAsync_ReturnsLinesThatArriveOneByteAtATime()
    {
        var bytes = Encoding.UTF8.GetBytes("{\"a\":1}\n {\"b\":2}\n");
        await using var subject = new QueryApiEventStream(new OneByteAtATimeStream(bytes), _parser);

        var result = await ReadLinesAsync(subject);

        result.Should().Equal("{\"a\":1}", " {\"b\":2}");
    }

    [Fact]
    public async Task ReadAsync_ReturnsALineLongerThanAnyReadBuffer()
    {
        var longLine = "{\"a\":\"" + new string('x', 200_000) + "\"}";
        await using var subject = new QueryApiEventStream(Body(longLine + "\n {\"b\":2}\n"), _parser);

        var result = await ReadLinesAsync(subject);

        result.Should().Equal(longLine, " {\"b\":2}");
    }

    [Fact]
    public async Task ReadAsync_ReturnsEnd_OnceTheStreamIsExhausted()
    {
        await using var subject = new QueryApiEventStream(Body("{\"a\":1}\n"), _parser);
        await subject.ReadAsync();

        var result = await subject.ReadAsync();

        result.Should().BeOfType<QueryApiEndEvent>();
    }

    [Fact]
    public async Task DisposeAsync_DisposesTheStream()
    {
        var body = Body("{\"a\":1}\n");
        var subject = new QueryApiEventStream(body, _parser);

        await subject.DisposeAsync();

        body.CanRead.Should().BeFalse();
    }

    private static MemoryStream Body(string text)
    {
        return new MemoryStream(Encoding.UTF8.GetBytes(text));
    }

    private static async Task<List<string>> ReadLinesAsync(IQueryApiEventStream stream)
    {
        var lines = new List<string>();
        while (await stream.ReadAsync() is QueryApiHeaderEvent header)
        {
            lines.Add(header.Fields![0]);
        }

        return lines;
    }

    private class OneByteAtATimeStream : MemoryStream
    {
        public OneByteAtATimeStream(byte[] bytes) : base(bytes)
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            return base.Read(buffer, offset, Math.Min(count, 1));
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            return base.ReadAsync(buffer[..Math.Min(buffer.Length, 1)], cancellationToken);
        }
    }
}

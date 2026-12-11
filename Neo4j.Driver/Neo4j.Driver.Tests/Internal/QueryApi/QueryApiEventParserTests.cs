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
using System.Linq;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Moq;
using Moq.AutoMock;
using Neo4j.Driver.Internal.QueryApi;
using Neo4j.Driver.Tests.Internal.Core;
using Xunit;

namespace Neo4j.Driver.Tests.Internal.QueryApi;

public class QueryApiEventParserTests
{
    private readonly AutoMocker _autoMocker = AutoMocker.ForTesting<QueryApiEventParser>();
    private readonly QueryApiEventParser _subject;

    public QueryApiEventParserTests()
    {
        _subject = _autoMocker.CreateInstance<QueryApiEventParser>();
    }

    [Fact]
    public void Parse_Header_ReturnsTheFields()
    {
        var result = _subject.Parse(Line("""{"$event":"Header","_body":{"fields":["x","s"]}}"""));

        result.Should().BeOfType<QueryApiHeaderEvent>().Which.Fields.Should().Equal("x", "s");
    }

    [Fact]
    public void Parse_HeaderWithoutFields_ReturnsNullFields()
    {
        var result = _subject.Parse(Line("""{"$event":"Header","_body":{}}"""));

        result.Should().BeOfType<QueryApiHeaderEvent>().Which.Fields.Should().BeNull();
    }

    [Fact]
    public void Parse_Record_ReturnsTheValues()
    {
        var result = _subject.Parse(
            Line("""{"$event":"Record","_body":[{"$type":"Integer","_value":"1"},{"$type":"String","_value":"a"}]}"""));

        result.Should().BeOfType<QueryApiRecordEvent>()
            .Which.Values.Select(value => value.GetRawText())
            .Should().Equal("""{"$type":"Integer","_value":"1"}""", """{"$type":"String","_value":"a"}""");
    }

    [Fact]
    public void Parse_Record_ValuesOutliveTheLine()
    {
        var bytes = Encoding.UTF8.GetBytes("""{"$event":"Record","_body":[{"$type":"Integer","_value":"1"}]}""");

        var result = _subject.Parse(new ReadOnlySequence<byte>(bytes));
        Array.Clear(bytes);

        result.Should().BeOfType<QueryApiRecordEvent>()
            .Which.Values.Single().GetRawText().Should().Be("""{"$type":"Integer","_value":"1"}""");
    }

    [Fact]
    public void Parse_Summary_ReturnsTheDeserializedBody()
    {
        var body = new QueryApiResultBody { Bookmarks = ["b1"] };
        _autoMocker.GetMock<IJsonDeserializer>()
            .Setup(x => x.MapObject<QueryApiResultBody>(
                It.Is<JsonElement>(e => e.GetRawText() == """{"bookmarks":["b1"]}"""),
                It.IsAny<JsonNamingPolicy?>()))
            .Returns(body);

        var result = _subject.Parse(Line("""{"$event":"Summary","_body":{"bookmarks":["b1"]}}"""));

        result.Should().BeOfType<QueryApiSummaryEvent>().Which.Body.Should().BeSameAs(body);
    }

    [Fact]
    public void Parse_Error_ReturnsTheDeserializedErrors()
    {
        QueryApiErrorBody[] errors = [new("Neo.ClientError.Statement.ArithmeticError", "/ by zero")];
        _autoMocker.GetMock<IJsonDeserializer>()
            .Setup(x => x.MapObject<QueryApiErrorBody[]>(
                It.Is<JsonElement>(e => e.GetRawText() ==
                    """[{"code":"Neo.ClientError.Statement.ArithmeticError","message":"/ by zero"}]"""),
                It.IsAny<JsonNamingPolicy?>()))
            .Returns(errors);

        var result = _subject.Parse(
            Line("""{"$event":"Error","_body":[{"code":"Neo.ClientError.Statement.ArithmeticError","message":"/ by zero"}]}"""));

        result.Should().BeOfType<QueryApiErrorEvent>().Which.Errors.Should().BeSameAs(errors);
    }

    [Fact]
    public void Parse_ToleratesTheSpaceTheServerPutsBeforeEachLaterLine()
    {
        var result = _subject.Parse(Line(""" {"$event":"Header","_body":{"fields":["x"]}}"""));

        result.Should().BeOfType<QueryApiHeaderEvent>().Which.Fields.Should().Equal("x");
    }

    private static ReadOnlySequence<byte> Line(string json)
    {
        return new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(json));
    }
}

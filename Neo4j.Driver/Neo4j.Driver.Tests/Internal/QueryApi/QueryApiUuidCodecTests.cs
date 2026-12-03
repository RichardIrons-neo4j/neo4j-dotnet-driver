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
#nullable enable

using System;
using System.Text.Json;
using FluentAssertions;
using Moq;
using Moq.AutoMock;
using Neo4j.Driver.Internal.QueryApi;
using Neo4j.Driver.Tests.Internal.Core;
using Xunit;
using static Neo4j.Driver.Tests.Internal.QueryApi.QueryApiCodecAssert;

namespace Neo4j.Driver.Tests.Internal.QueryApi;

public class QueryApiUuidCodecTests
{
    private static readonly Guid Uuid = Guid.Parse("550e8400-e29b-41d4-a716-446655440000");

    private readonly AutoMocker _autoMocker = AutoMocker.ForTesting<QueryApiUuidCodec>();
    private readonly QueryApiUuidCodec _subject;

    public QueryApiUuidCodecTests()
    {
        _autoMocker.StubEnvelopes();
        _subject = _autoMocker.CreateInstance<QueryApiUuidCodec>();
    }

    [Fact]
    public void Write_ReturnsTypedEnvelope_WithTheCanonicalLowercaseForm()
    {
        var result = _subject.Write(Uuid, Mock.Of<IJsonValueEncoder>())!;

        result["$type"]!.GetValue<string>().Should().Be("UUID");
        result["_value"]!.GetValue<string>().Should().Be("550e8400-e29b-41d4-a716-446655440000");
    }

    [Fact]
    public void Write_Throws_WhenTheValueIsNull()
    {
        var write = () => _subject.Write(null, Mock.Of<IJsonValueEncoder>());

        write.Should().Throw<ArgumentNullException>();
    }

    [Theory]
    [InlineData("550e8400-e29b-41d4-a716-446655440000")]
    [InlineData("550E8400-E29B-41D4-A716-446655440000")]
    public void Read_ReturnsGuid(string wire)
    {
        using var document = JsonDocument.Parse($$"""{"$type":"UUID","_value":"{{wire}}"}""");

        var result = _subject.Read(document.RootElement, Mock.Of<IJsonValueDecoder>());

        result.Should().Be(Uuid);
    }

    [Fact]
    public void Read_Throws_WhenTheValueIsNotAUuid()
    {
        using var document = JsonDocument.Parse("""{"$type":"UUID","_value":"not-a-uuid"}""");

        var read = () => _subject.Read(document.RootElement, Mock.Of<IJsonValueDecoder>());

        read.Should().Throw<ProtocolException>().Which.Message.Should().Contain("not-a-uuid");
    }

    [Fact]
    public void CanRead_CorrectTypes()
    {
        CanRead(_subject, "UUID");
    }

    [Fact]
    public void CanWrite_CorrectTypes()
    {
        CanWrite(_subject, typeof(Guid));
    }

    [Fact]
    public void UuidCodec_RequiresV1_2()
    {
        var result = _subject.RequiredVersion;

        result.Should().Be(QueryApiMediaVersion.V1_2);
    }
}

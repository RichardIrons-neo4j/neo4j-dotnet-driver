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
using System.Text.Json.Nodes;

namespace Neo4j.Driver.Internal.QueryApi;

internal class QueryApiUuidCodec : IQueryApiTypeCodec
{
    private readonly IQueryApiValueFormat _valueFormat;

    public QueryApiUuidCodec(IQueryApiValueFormat valueFormat)
    {
        _valueFormat = valueFormat;
    }

    public QueryApiMediaVersion RequiredVersion => QueryApiMediaVersion.V1_2;

    public bool CanRead(string typeName)
    {
        return typeName == "UUID";
    }

    public object? Read(JsonElement element, IJsonValueDecoder recurse)
    {
        var value = element.GetProperty("_value").GetString()
            ?? throw new ProtocolException("UUID value was null.");

        return Guid.TryParseExact(value, "D", out var uuid)
            ? uuid
            : throw new ProtocolException($"UUID value '{value}' is not a valid UUID.");
    }

    public bool CanWrite(object? value)
    {
        return value is Guid;
    }

    public JsonNode? Write(object? value, IJsonValueEncoder recurse)
    {
        ArgumentNullException.ThrowIfNull(value);
        var text = ((Guid)value).ToString("D");
        return _valueFormat.CreateTypedEnvelope("UUID", JsonValue.Create(text));
    }
}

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

using System.Buffers;
using System.Linq;
using System.Text.Json;

namespace Neo4j.Driver.Internal.QueryApi;

internal class QueryApiEventParser : IQueryApiEventParser
{
    private readonly IJsonDeserializer _jsonDeserializer;

    public QueryApiEventParser(IJsonDeserializer jsonDeserializer)
    {
        _jsonDeserializer = jsonDeserializer;
    }

    public QueryApiEvent Parse(ReadOnlySequence<byte> line)
    {
        using var document = JsonDocument.Parse(line);
        var eventName = document.RootElement.GetProperty("$event").GetString();
        var body = document.RootElement.GetProperty("_body");

        return eventName switch
        {
            "Header" => new QueryApiHeaderEvent(ReadFields(body)),
            "Record" => new QueryApiRecordEvent(body.Clone().EnumerateArray().ToArray()),
            "Summary" => new QueryApiSummaryEvent(_jsonDeserializer.MapObject<QueryApiResultBody>(body, null)),
            "Error" => new QueryApiErrorEvent(_jsonDeserializer.MapObject<QueryApiErrorBody[]>(body, null)),
            _ => throw new ProtocolException($"Unknown Query API event \"{eventName}\".")
        };
    }

    private static string[]? ReadFields(JsonElement body)
    {
        if (!body.TryGetProperty("fields", out var fields))
        {
            return null;
        }

        return fields
            .EnumerateArray()
            .Select(field => field.GetString() ?? throw new ProtocolException("Query API header field was null."))
            .ToArray();
    }
}

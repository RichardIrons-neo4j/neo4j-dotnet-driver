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
using System.IO;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;

namespace Neo4j.Driver.Internal.QueryApi;

internal class QueryApiEventStream : IQueryApiEventStream
{
    private readonly IQueryApiEventParser _parser;
    private readonly PipeReader _reader;

    public QueryApiEventStream(Stream stream, IQueryApiEventParser parser)
    {
        _reader = PipeReader.Create(stream, new StreamPipeReaderOptions(leaveOpen: false));
        _parser = parser;
    }

    public async ValueTask<QueryApiEvent> ReadAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            var result = await _reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            var buffer = result.Buffer;

            if (TrySliceLine(ref buffer, out var line))
            {
                return ParseAndAdvance(line, buffer.Start);
            }

            if (result.IsCompleted)
            {
                return buffer.IsEmpty ? new QueryApiEndEvent() : ParseAndAdvance(buffer, buffer.End);
            }

            _reader.AdvanceTo(buffer.Start, buffer.End);
        }
    }

    public ValueTask DisposeAsync()
    {
        return _reader.CompleteAsync();
    }

    private QueryApiEvent ParseAndAdvance(ReadOnlySequence<byte> line, SequencePosition consumed)
    {
        var parsed = _parser.Parse(line);
        _reader.AdvanceTo(consumed);
        return parsed;
    }

    private static bool TrySliceLine(ref ReadOnlySequence<byte> buffer, out ReadOnlySequence<byte> line)
    {
        var newline = buffer.PositionOf((byte)'\n');
        if (newline is null)
        {
            line = default;
            return false;
        }

        line = buffer.Slice(0, newline.Value);
        buffer = buffer.Slice(buffer.GetPosition(1, newline.Value));
        return true;
    }
}

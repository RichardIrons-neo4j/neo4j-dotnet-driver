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
using System.Threading;
using System.Threading.Tasks;
using Neo4j.Driver.Internal.QueryApi;

namespace Neo4j.Driver.Tests.Internal.QueryApi;

internal class FakeQueryApiEventStream : IQueryApiEventStream
{
    private readonly Queue<QueryApiEvent> _events;
    private bool _reading;

    public FakeQueryApiEventStream(params QueryApiEvent[] events)
    {
        _events = new Queue<QueryApiEvent>(events);
    }

    public bool HangsWhenExhausted { get; init; }

    public bool Disposed { get; private set; }

    public Task? ReadsWaitFor { get; set; }

    public ValueTask<QueryApiEvent> ReadAsync(CancellationToken cancellationToken = default)
    {
        if (_reading)
        {
            throw new InvalidOperationException("Concurrent reads on one event stream.");
        }

        return ReadsWaitFor is null ? NextEvent() : WaitThenReadAsync(ReadsWaitFor);
    }

    private async ValueTask<QueryApiEvent> WaitThenReadAsync(Task gate)
    {
        _reading = true;
        await gate;
        _reading = false;
        return await NextEvent();
    }

    private ValueTask<QueryApiEvent> NextEvent()
    {
        if (_events.TryDequeue(out var next))
        {
            return new ValueTask<QueryApiEvent>(next);
        }

        return HangsWhenExhausted
            ? new ValueTask<QueryApiEvent>(new TaskCompletionSource<QueryApiEvent>().Task)
            : new ValueTask<QueryApiEvent>(new QueryApiEndEvent());
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return default;
    }
}

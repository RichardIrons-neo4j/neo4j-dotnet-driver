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
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Neo4j.Driver.Internal.QueryApi;

internal class QueryApiHttpTransport : IQueryApiHttpTransport
{
    private readonly HttpClient _client;
    private readonly ILogger _logger;
    private bool _disposed;

    public QueryApiHttpTransport(ILogger logger, HttpClient client)
    {
        _logger = logger;
        _client = client;
    }

    public async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(
                nameof(QueryApiHttpTransport),
                "Failed to acquire a new connection as the driver has already been disposed.");
        }

        _logger.LogDebug("Sending {method} request to {uri}", request.Method, request.RequestUri);
        HttpResponseMessage response;
        try
        {
            response = await _client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (HttpRequestException e) when (!cancellationToken.IsCancellationRequested && IsTlsFailure(e))
        {
            throw new ServiceUnavailableException(
                $"Failed to establish encrypted connection with server {request.RequestUri}.",
                e);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested && IsConnectionFailure(e))
        {
            throw ConnectionBroken(e);
        }

        _logger.LogDebug(
            "{method} {uri} returned {statusCode}", request.Method, request.RequestUri, (int)response.StatusCode);

        await MapConnectionFailuresInBodyAsync(response, cancellationToken).ConfigureAwait(false);
        return response;
    }

    private async Task MapConnectionFailuresInBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var content = new StreamContent(new ConnectionFailureMappingStream(body));
        foreach (var header in response.Content.Headers)
        {
            content.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        response.Content = content;
    }

    private static ServiceUnavailableException ConnectionBroken(Exception exception)
    {
        return new ServiceUnavailableException(
            $"Connection with the server breaks due to {exception.GetType().Name}: {exception.Message}",
            exception);
    }

    private static bool IsTlsFailure(HttpRequestException exception)
    {
        return exception.InnerException is System.Security.Authentication.AuthenticationException;
    }

    private static bool IsConnectionFailure(Exception exception)
    {
        return exception.IsConnectionError() || exception is TaskCanceledException { InnerException: TimeoutException };
    }

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        return ValueTask.CompletedTask;
    }

    private class ConnectionFailureMappingStream : Stream
    {
        private readonly Stream _inner;

        public ConnectionFailureMappingStream(Stream inner)
        {
            _inner = inner;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try
            {
                return await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested && IsConnectionFailure(e))
            {
                throw ConnectionBroken(e);
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            try
            {
                return _inner.Read(buffer, offset, count);
            }
            catch (Exception e) when (IsConnectionFailure(e))
            {
                throw ConnectionBroken(e);
            }
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await _inner.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.Remoting;
using System.Threading;
using System.Threading.Tasks;

namespace Net4x.Runtime.Remoting.Internal.Transport
{
    internal enum FrameKind : byte
    {
        Request = 1,
        Response = 2,
        Fault = 3,
        OneWay = 4,
        Ping = 5,
        Pong = 6,
        Close = 7,
    }

    internal readonly struct Frame
    {
        public Frame(FrameKind kind, uint correlationId, byte[] payload)
        {
            Kind = kind;
            CorrelationId = correlationId;
            Payload = payload;
        }

        public FrameKind Kind { get; }
        public uint CorrelationId { get; }
        public byte[] Payload { get; }
    }

    /// <summary>
    /// A symmetric, multiplexed frame connection.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Both ends may originate a request on the same connection, and many calls can be in flight at
    /// once, correlated by id. This is what makes client callbacks work without the client listening on
    /// a port: a server calling back into a client-supplied object simply sends a Request in the
    /// reverse direction over the connection the client already opened.
    /// </para>
    /// <para>
    /// That is a deliberate improvement over .NET Framework remoting, which required the client to
    /// register its own receiver channel and be externally addressable. See docs/deviations.md.
    /// </para>
    /// </remarks>
    internal sealed class FramedConnection : IDisposable
    {
        /// <summary>Guards against a malicious or corrupt length prefix allocating unbounded memory.</summary>
        public static int MaxFrameLength { get; set; } = 64 * 1024 * 1024;

        private const int HeaderSize = sizeof(byte) + sizeof(uint);   // kind + correlation id

        private readonly Stream _stream;
        private readonly ConcurrentDictionary<uint, TaskCompletionSource<Frame>> _pending = new();
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly CancellationTokenSource _shutdown = new();
        private readonly Func<byte[], byte[]>? _requestHandler;

        private static int _nextId;

        private int _correlationCounter;
        private int _disposed;

        public FramedConnection(Stream stream, Func<byte[], byte[]>? requestHandler, string description)
        {
            _stream = stream ?? throw new ArgumentNullException(nameof(stream));
            _requestHandler = requestHandler;
            Description = description;
            _ = Task.Run(ReadLoopAsync);
        }

        public string Description { get; }

        /// <summary>
        /// Unique for the life of the process, and used to key proxies bound to this connection.
        /// </summary>
        /// <remarks>
        /// A hash code will not do. It is not unique, and two live connections that shared one would
        /// share a proxy — sending a callback to the wrong peer, silently.
        /// </remarks>
        public int Id { get; } = Interlocked.Increment(ref _nextId);

        public bool IsOpen => Volatile.Read(ref _disposed) == 0;

        /// <summary>Raised when the connection dies, so pools can evict it.</summary>
        public event Action<FramedConnection>? Closed;

        // ---------------------------------------------------------------- send

        public byte[] SendRequest(byte[] payload, TimeSpan timeout)
        {
            EnsureOpen();

            var id = NextCorrelationId();
            var tcs = new TaskCompletionSource<Frame>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = tcs;

            try
            {
                WriteFrame(FrameKind.Request, id, payload);

                bool completed;
                try
                {
                    completed = timeout <= TimeSpan.Zero || timeout == Timeout.InfiniteTimeSpan
                        ? tcs.Task.Wait(Timeout.Infinite)
                        : tcs.Task.Wait(timeout);
                }
                catch (AggregateException aggregate) when (aggregate.InnerException != null)
                {
                    // Wait wraps whatever FailAll set. Unwrapping it here is what keeps the documented
                    // "connection lost surfaces as RemotingException" contract true for callers —
                    // an AggregateException slips past every catch block written against it.
                    ExceptionDispatchInfo.Capture(aggregate.InnerException).Throw();
                    throw;   // unreachable; the compiler cannot see that Throw() does not return
                }

                if (!completed)
                    throw new RemotingTimeoutException(
                        $"The remote call did not complete within {timeout}. Endpoint: {Description}.");

                var frame = tcs.Task.GetAwaiter().GetResult();
                if (frame.Kind == FrameKind.Fault)
                    throw new RemotingException(
                        "The remote endpoint reported a transport fault: " +
                        System.Text.Encoding.UTF8.GetString(frame.Payload));

                return frame.Payload;
            }
            finally
            {
                _pending.TryRemove(id, out _);
            }
        }

        public void SendOneWay(byte[] payload)
        {
            EnsureOpen();
            WriteFrame(FrameKind.OneWay, 0, payload);
        }

        private uint NextCorrelationId()
        {
            // 0 is reserved for frames that carry no correlation (OneWay, Ping).
            while (true)
            {
                var id = unchecked((uint)Interlocked.Increment(ref _correlationCounter));
                if (id != 0) return id;
            }
        }

        private void WriteFrame(FrameKind kind, uint correlationId, byte[] payload)
        {
            var total = HeaderSize + payload.Length;

            // Caught here rather than at the peer, which would only be able to say "invalid frame
            // length" — a protocol error, when the real answer is that this message is too big.
            if (total > MaxFrameLength)
                throw new RemotingException(
                    $"This message serializes to {total} bytes, which is larger than the {MaxFrameLength}-byte " +
                    "limit the far side will accept. Send less in one call, or raise " +
                    "RemotingConfiguration.MaxFrameLength on both ends.");

            var buffer = ArrayPool<byte>.Shared.Rent(sizeof(uint) + total);
            try
            {
                WriteUInt32(buffer, 0, (uint)total);
                buffer[4] = (byte)kind;
                WriteUInt32(buffer, 5, correlationId);
                Buffer.BlockCopy(payload, 0, buffer, 9, payload.Length);

                // One writer at a time: interleaved frames on the wire would be unrecoverable.
                _writeLock.Wait();
                try
                {
                    _stream.Write(buffer, 0, sizeof(uint) + total);
                    _stream.Flush();
                }
                finally
                {
                    _writeLock.Release();
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or System.Net.Sockets.SocketException)
            {
                FailAll(ex);
                throw new RemotingConnectionException($"The connection to {Description} was lost while sending.", ex);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        // ---------------------------------------------------------------- receive

        private async Task ReadLoopAsync()
        {
            var lengthBuffer = new byte[sizeof(uint)];
            var headerBuffer = new byte[HeaderSize];
            try
            {
                while (!_shutdown.IsCancellationRequested)
                {
                    if (!await ReadExactlyAsync(lengthBuffer, 0, sizeof(uint)).ConfigureAwait(false))
                        break;   // clean EOF

                    var total = (int)ReadUInt32(lengthBuffer, 0);
                    if (total < HeaderSize || total > MaxFrameLength)
                        throw new RemotingException(
                            $"Invalid frame length {total} from {Description}. The stream is corrupt or the peer " +
                            "is not speaking this protocol.");

                    if (!await ReadExactlyAsync(headerBuffer, 0, HeaderSize).ConfigureAwait(false))
                        break;

                    var kind = (FrameKind)headerBuffer[0];
                    var correlationId = ReadUInt32(headerBuffer, 1);

                    // Straight into the array the payload will be handed on in: reading the whole frame
                    // and then copying the payload out of it allocated every frame twice.
                    var payload = new byte[total - HeaderSize];
                    if (payload.Length > 0 &&
                        !await ReadExactlyAsync(payload, 0, payload.Length).ConfigureAwait(false))
                        break;

                    Dispatch(new Frame(kind, correlationId, payload));
                }
                FailAll(new RemotingConnectionException($"The connection to {Description} was closed by the remote endpoint."));
            }
            catch (Exception ex)
            {
                FailAll(ex);
            }
            finally
            {
                Dispose();
            }
        }

        private void Dispatch(Frame frame)
        {
            switch (frame.Kind)
            {
                case FrameKind.Response:
                case FrameKind.Fault:
                    if (_pending.TryGetValue(frame.CorrelationId, out var tcs))
                        tcs.TrySetResult(frame);
                    return;

                case FrameKind.Ping:
                    WriteFrameSafe(FrameKind.Pong, 0, Array.Empty<byte>());
                    return;

                case FrameKind.Pong:
                    return;

                case FrameKind.Close:
                    Dispose();
                    return;

                case FrameKind.Request:
                case FrameKind.OneWay:
                    // Handled off the read loop: a handler that blocks must not stall the connection,
                    // which would deadlock any nested or concurrent call.
                    ThreadPool.QueueUserWorkItem(static state =>
                    {
                        var (self, f) = ((FramedConnection, Frame))state!;
                        self.HandleIncoming(f);
                    }, (this, frame));
                    return;
            }
        }

        private void HandleIncoming(Frame frame)
        {
            if (_requestHandler == null)
            {
                if (frame.Kind == FrameKind.Request)
                    WriteFrameSafe(FrameKind.Fault, frame.CorrelationId,
                        System.Text.Encoding.UTF8.GetBytes("This endpoint does not accept incoming calls."));
                return;
            }

            try
            {
                // Publish the connection for the duration of the dispatch, so any reference the peer
                // sent us that has no dialable url can bind its callbacks back to this connection.
                ConnectionContext.Current = this;
                var response = _requestHandler(frame.Payload);
                if (frame.Kind == FrameKind.Request)
                    WriteFrameSafe(FrameKind.Response, frame.CorrelationId, response);
            }
            catch (Exception ex)
            {
                // Reaching here means the dispatcher could not even produce a fault message; a normal
                // server-side exception travels inside a Response as part of the return message.
                if (frame.Kind == FrameKind.Request)
                    WriteFrameSafe(FrameKind.Fault, frame.CorrelationId,
                        System.Text.Encoding.UTF8.GetBytes(ex.ToString()));
            }
            finally
            {
                ConnectionContext.Current = null;
            }
        }

        private void WriteFrameSafe(FrameKind kind, uint correlationId, byte[] payload)
        {
            try { WriteFrame(kind, correlationId, payload); }
            catch (Exception) { /* the connection is going away; the read loop will clean up */ }
        }

        private async Task<bool> ReadExactlyAsync(byte[] buffer, int offset, int count)
        {
            var read = 0;
            while (read < count)
            {
                var n = await _stream.ReadAsync(buffer, offset + read, count - read, _shutdown.Token).ConfigureAwait(false);
                if (n == 0) return false;
                read += n;
            }
            return true;
        }

        /// <summary>
        /// Completes every waiter with the failure, normalised to <see cref="RemotingException"/>.
        /// </summary>
        /// <remarks>
        /// The read loop fails with whatever the socket threw — usually <see cref="IOException"/>. Handed
        /// on raw it slips past every <c>catch (RemotingException)</c> written against the documented
        /// contract, including the AppDomainUnloadedException translation in Net4x.AppDomain.
        /// </remarks>
        private void FailAll(Exception ex)
        {
            var failure = ex as RemotingException
                ?? new RemotingConnectionException($"The connection to {Description} was lost.", ex);

            foreach (var kv in _pending)
                kv.Value.TrySetException(failure);
            _pending.Clear();
        }

        // ---------------------------------------------------------------- lifetime

        private void EnsureOpen()
        {
            if (!IsOpen)
                throw new RemotingConnectionException($"The connection to {Description} is closed.");
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            try { _shutdown.Cancel(); } catch { /* already disposed */ }
            FailAll(new RemotingConnectionException($"The connection to {Description} was closed."));
            try { _stream.Dispose(); } catch { /* best effort */ }
            _shutdown.Dispose();
            _writeLock.Dispose();
            Closed?.Invoke(this);
        }

        private static void WriteUInt32(byte[] buffer, int offset, uint value)
        {
            buffer[offset] = (byte)value;
            buffer[offset + 1] = (byte)(value >> 8);
            buffer[offset + 2] = (byte)(value >> 16);
            buffer[offset + 3] = (byte)(value >> 24);
        }

        private static uint ReadUInt32(byte[] buffer, int offset)
            => (uint)(buffer[offset] | (buffer[offset + 1] << 8) | (buffer[offset + 2] << 16) | (buffer[offset + 3] << 24));
    }
}

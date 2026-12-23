// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace XenoAtom.Qmp;

/// <summary>
/// Asynchronous client for the QEMU Machine Protocol (QMP).
/// Supports correlated commands, interleaved asynchronous events, bounded message framing,
/// schema discovery, screen capture commands, and input event injection.
/// </summary>
public sealed class QmpClient : IAsyncDisposable
{
    private readonly Stream _stream;
    private readonly bool _leaveOpen;
    private readonly QmpClientOptions _options;
    private readonly BoundedLineReader _lineReader;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<string, PendingCommand> _pendingCommands = new(StringComparer.Ordinal);
    private readonly Channel<QmpEvent> _eventChannel;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly CancellationToken _lifetimeToken;
    private readonly Lock _stateLock = new();

    private Task? _readLoopTask;
    private long _nextCommandId;
    private volatile Exception? _disconnectException;
    private volatile bool _isConnected;
    private int _disposed;

    private QmpClient(Stream stream, bool leaveOpen, QmpClientOptions options, QmpGreeting greeting, BoundedLineReader reader)
    {
        _stream = stream;
        _leaveOpen = leaveOpen;
        _options = options;
        _lineReader = reader;
        _lifetimeToken = _lifetimeCts.Token;
        Greeting = greeting;
        _isConnected = true;

        _eventChannel = Channel.CreateBounded<QmpEvent>(new BoundedChannelOptions(options.EventQueueCapacity)
        {
            SingleWriter = true,
            SingleReader = false,
            FullMode = options.EventQueueFullMode,
        });
    }

    /// <summary>
    /// Gets the QMP greeting received from QEMU when the connection was established.
    /// </summary>
    public QmpGreeting Greeting { get; }

    /// <summary>
    /// Gets a value indicating whether the underlying QMP transport is currently connected.
    /// </summary>
    public bool IsConnected => _isConnected && Volatile.Read(ref _disposed) == 0;

    internal int PendingCommandCount => _pendingCommands.Count;

    /// <summary>
    /// Occurs synchronously on the reader loop when an asynchronous QMP event is received.
    /// Subscribers should perform minimal non-blocking work and avoid throwing exceptions.
    /// </summary>
    public event Action<QmpEvent>? EventReceived;

    /// <summary>
    /// Connects a <see cref="QmpClient"/> over an existing transport <see cref="Stream"/>,
    /// reads the QMP greeting, and negotiates capabilities via <c>qmp_capabilities</c>.
    /// </summary>
    /// <param name="stream">A readable and writable QMP transport stream.</param>
    /// <param name="options">Optional client options.</param>
    /// <param name="leaveOpen"><see langword="true"/> to leave <paramref name="stream"/> open when this client is disposed.</param>
    /// <param name="cancellationToken">A cancellation token for the handshake.</param>
    /// <returns>An initialized and negotiated <see cref="QmpClient"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="stream"/> is null.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="stream"/> is not readable and writable.</exception>
    /// <exception cref="QmpProtocolException">Thrown when the QMP greeting or negotiation fails.</exception>
    /// <exception cref="TimeoutException">Thrown when the handshake exceeds <see cref="QmpClientOptions.HandshakeTimeout"/>.</exception>
    public static async Task<QmpClient> ConnectAsync(
        Stream stream,
        QmpClientOptions? options = null,
        bool leaveOpen = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead || !stream.CanWrite)
        {
            throw new ArgumentException("QMP stream must support both reading and writing.", nameof(stream));
        }

        var effectiveOptions = (options ?? new QmpClientOptions()).Clone();
        var reader = new BoundedLineReader(stream, effectiveOptions.MaxMessageBytes);

        using var handshakeCts = CreateTimeoutCts(effectiveOptions.HandshakeTimeout, cancellationToken);
        CancellationToken handshakeToken = handshakeCts.Token;

        QmpGreeting greeting;
        try
        {
            greeting = await ReadGreetingAsync(reader, handshakeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && effectiveOptions.HandshakeTimeout != Timeout.InfiniteTimeSpan)
        {
            if (!leaveOpen)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }

            throw new TimeoutException($"Timed out waiting for QMP greeting after {effectiveOptions.HandshakeTimeout}.");
        }
        catch
        {
            if (!leaveOpen)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }

        var client = new QmpClient(stream, leaveOpen, effectiveOptions, greeting, reader);
        try
        {
            client.StartReadLoop();
            await client.NegotiateCapabilitiesAsync(handshakeToken, cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Connects a <see cref="QmpClient"/> to a TCP or Unix domain socket endpoint and negotiates QMP capabilities.
    /// </summary>
    /// <param name="endPoint">The target <see cref="IPEndPoint"/>, <see cref="DnsEndPoint"/>, or <see cref="UnixDomainSocketEndPoint"/>.</param>
    /// <param name="options">Optional client options.</param>
    /// <param name="cancellationToken">A cancellation token for connecting and handshake.</param>
    /// <returns>An initialized and negotiated <see cref="QmpClient"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="endPoint"/> is null.</exception>
    /// <exception cref="NotSupportedException">Thrown when <paramref name="endPoint"/> is not a supported socket endpoint type.</exception>
    public static async Task<QmpClient> ConnectAsync(
        EndPoint endPoint,
        QmpClientOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(endPoint);

        Socket socket = endPoint switch
        {
            UnixDomainSocketEndPoint => new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified),
            IPEndPoint ip => new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true },
            DnsEndPoint => new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true },
            _ => throw new NotSupportedException($"Unsupported QMP endpoint type '{endPoint.GetType().FullName}'."),
        };

        try
        {
            await socket.ConnectAsync(endPoint, cancellationToken).ConfigureAwait(false);
            var networkStream = new NetworkStream(socket, ownsSocket: true);
            return await ConnectAsync(networkStream, options, leaveOpen: false, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Connects a <see cref="QmpClient"/> to a QMP TCP server.
    /// </summary>
    /// <param name="host">The hostname or IP address.</param>
    /// <param name="port">The TCP port number.</param>
    /// <param name="options">Optional client options.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>An initialized and negotiated <see cref="QmpClient"/>.</returns>
    public static Task<QmpClient> ConnectTcpAsync(
        string host,
        int port,
        QmpClientOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        if (port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), port, "TCP port must be between 1 and 65535.");
        }

        EndPoint ep = IPAddress.TryParse(host, out var ip)
            ? new IPEndPoint(ip, port)
            : new DnsEndPoint(host, port);

        return ConnectAsync(ep, options, cancellationToken);
    }

    /// <summary>
    /// Connects a <see cref="QmpClient"/> to a QMP Unix domain socket.
    /// </summary>
    /// <param name="socketPath">The filesystem path of the Unix domain socket.</param>
    /// <param name="options">Optional client options.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>An initialized and negotiated <see cref="QmpClient"/>.</returns>
    public static Task<QmpClient> ConnectUnixAsync(
        string socketPath,
        QmpClientOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(socketPath);
        return ConnectAsync(new UnixDomainSocketEndPoint(socketPath), options, cancellationToken);
    }

    /// <summary>
    /// Reads asynchronous QMP events emitted by QEMU until the connection closes or <paramref name="cancellationToken"/> is canceled.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>An asynchronous stream of <see cref="QmpEvent"/> items.</returns>
    public async IAsyncEnumerable<QmpEvent> ReadEventsAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (QmpEvent qmpEvent in _eventChannel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return qmpEvent;
        }
    }

    /// <summary>
    /// Executes an arbitrary QMP command and returns its cloned JSON <c>return</c> payload.
    /// </summary>
    /// <param name="command">The QMP command name (for example <c>query-status</c>).</param>
    /// <param name="arguments">Optional JSON object arguments.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The cloned <see cref="JsonElement"/> from the QMP <c>return</c> field.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="command"/> is empty or <paramref name="arguments"/> is not a JSON object.</exception>
    /// <exception cref="ObjectDisposedException">Thrown when the client has been disposed.</exception>
    /// <exception cref="QmpCommandException">Thrown when QEMU returns a structured QMP error.</exception>
    /// <exception cref="QmpProtocolException">Thrown when the QMP connection fails or disconnects.</exception>
    /// <exception cref="TimeoutException">Thrown when the command exceeds <see cref="QmpClientOptions.DefaultCommandTimeout"/>.</exception>
    public Task<JsonElement> ExecuteAsync(string command, JsonElement? arguments = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        if (arguments is { ValueKind: not JsonValueKind.Object and not JsonValueKind.Undefined and not JsonValueKind.Null })
        {
            throw new ArgumentException("QMP command arguments must be a JSON object.", nameof(arguments));
        }

        return ExecuteCoreAsync(
            command,
            arguments is { ValueKind: JsonValueKind.Object } obj
                ? (writer =>
                {
                    writer.WritePropertyName("arguments");
                    obj.WriteTo(writer);
                })
                : null,
            _options.DefaultCommandTimeout,
            cancellationToken);
    }

    /// <summary>
    /// Queries the current VM run-state via <c>query-status</c>.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The current <see cref="QmpVmStatus"/>.</returns>
    public async Task<QmpVmStatus> QueryStatusAsync(CancellationToken cancellationToken = default)
    {
        JsonElement result = await ExecuteCoreAsync("query-status", writeArguments: null, _options.DefaultCommandTimeout, cancellationToken).ConfigureAwait(false);
        return result.Deserialize(QmpJsonContext.Default.QmpVmStatus)
            ?? throw new QmpProtocolException("QMP 'query-status' returned null.");
    }

    /// <summary>
    /// Queries the list of QMP commands supported by the connected QEMU instance via <c>query-commands</c>.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The list of supported commands.</returns>
    public async Task<IReadOnlyList<QmpCommandInfo>> QueryCommandsAsync(CancellationToken cancellationToken = default)
    {
        JsonElement result = await ExecuteCoreAsync("query-commands", writeArguments: null, _options.DefaultCommandTimeout, cancellationToken).ConfigureAwait(false);
        return result.Deserialize(QmpJsonContext.Default.ListQmpCommandInfo)
            ?? throw new QmpProtocolException("QMP 'query-commands' returned null.");
    }

    /// <summary>
    /// Queries the QMP QAPI schema via <c>query-qmp-schema</c>.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The raw JSON array describing the QAPI schema.</returns>
    public Task<JsonElement> QueryQmpSchemaAsync(CancellationToken cancellationToken = default)
    {
        return ExecuteCoreAsync("query-qmp-schema", writeArguments: null, _options.DefaultCommandTimeout, cancellationToken);
    }

    /// <summary>
    /// Performs a hard system reset of the VM via <c>system_reset</c>.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token.</param>
    public async Task SystemResetAsync(CancellationToken cancellationToken = default)
    {
        _ = await ExecuteCoreAsync("system_reset", writeArguments: null, _options.DefaultCommandTimeout, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends an ACPI powerdown request to the guest via <c>system_powerdown</c>.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token.</param>
    public async Task SystemPowerdownAsync(CancellationToken cancellationToken = default)
    {
        _ = await ExecuteCoreAsync("system_powerdown", writeArguments: null, _options.DefaultCommandTimeout, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Pauses VM execution via <c>stop</c>.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token.</param>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        _ = await ExecuteCoreAsync("stop", writeArguments: null, _options.DefaultCommandTimeout, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Resumes a paused VM via <c>cont</c>.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token.</param>
    public async Task ContAsync(CancellationToken cancellationToken = default)
    {
        _ = await ExecuteCoreAsync("cont", writeArguments: null, _options.DefaultCommandTimeout, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Requests that QEMU exit cleanly via <c>quit</c>.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token.</param>
    public async Task QuitAsync(CancellationToken cancellationToken = default)
    {
        _ = await ExecuteCoreAsync("quit", writeArguments: null, _options.DefaultCommandTimeout, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Captures the VM display output to a file via <c>screendump</c>.
    /// </summary>
    /// <param name="filename">The destination file path written by QEMU.</param>
    /// <param name="format">Optional image format (<see cref="QmpImageFormat.Ppm"/> or <see cref="QmpImageFormat.Png"/>). Omit (<see langword="null"/>) to let QEMU use its default (PPM).</param>
    /// <param name="device">Optional QOM device ID of the display console.</param>
    /// <param name="head">Optional head index on a multi-head display device (requires <paramref name="device"/>).</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <exception cref="ArgumentException">Thrown when <paramref name="filename"/> is empty or <paramref name="head"/> is provided without <paramref name="device"/>.</exception>
    public async Task ScreendumpAsync(
        string filename,
        QmpImageFormat? format = null,
        string? device = null,
        int? head = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filename);
        if (head is not null && string.IsNullOrWhiteSpace(device))
        {
            throw new ArgumentException("The 'head' parameter requires 'device' to be specified.", nameof(head));
        }

        if (head is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(head), head, "Display head index must be non-negative.");
        }

        _ = await ExecuteCoreAsync(
            "screendump",
            writer =>
            {
                writer.WriteStartObject("arguments");
                writer.WriteString("filename", filename);
                if (!string.IsNullOrWhiteSpace(device))
                {
                    writer.WriteString("device", device);
                }

                if (head is int headIndex)
                {
                    writer.WriteNumber("head", headIndex);
                }

                if (format is QmpImageFormat fmt)
                {
                    writer.WriteString("format", fmt switch
                    {
                        QmpImageFormat.Ppm => "ppm",
                        QmpImageFormat.Png => "png",
                        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported QMP image format."),
                    });
                }

                writer.WriteEndObject();
            },
            _options.DefaultCommandTimeout,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends a batch of keyboard or pointer input events to the guest via <c>input-send-event</c>.
    /// </summary>
    /// <param name="events">The ordered sequence of input events to inject.</param>
    /// <param name="device">Optional QOM input device ID.</param>
    /// <param name="head">Optional console head index.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <exception cref="ArgumentException">Thrown when <paramref name="events"/> is empty or contains null items.</exception>
    public async Task SendInputEventsAsync(
        ReadOnlyMemory<QmpInputEvent> events,
        string? device = null,
        int? head = null,
        CancellationToken cancellationToken = default)
    {
        if (events.IsEmpty)
        {
            throw new ArgumentException("At least one input event must be provided.", nameof(events));
        }

        if (head is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(head), head, "Console head index must be non-negative.");
        }

        _ = await ExecuteCoreAsync(
            "input-send-event",
            writer =>
            {
                writer.WriteStartObject("arguments");
                if (!string.IsNullOrWhiteSpace(device))
                {
                    writer.WriteString("device", device);
                }

                if (head is int headIndex)
                {
                    writer.WriteNumber("head", headIndex);
                }

                writer.WriteStartArray("events");
                ReadOnlySpan<QmpInputEvent> span = events.Span;
                for (int i = 0; i < span.Length; i++)
                {
                    QmpInputEvent evt = span[i] ?? throw new ArgumentException($"Input event at index {i} is null.", nameof(events));
                    WriteInputEvent(writer, evt);
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            },
            _options.DefaultCommandTimeout,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Disposes the QMP client, cancels background reading, fails any in-flight commands, and closes the underlying stream unless <c>leaveOpen</c> was specified.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        OnTransportFault(new ObjectDisposedException(nameof(QmpClient)));

        if (!_leaveOpen)
        {
            try
            {
                await _stream.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // Ignore transport teardown errors during disposal.
            }
        }

        if (_readLoopTask is not null)
        {
            try
            {
                await _readLoopTask.ConfigureAwait(false);
            }
            catch
            {
                // Reader loop handles and stores its own faults.
            }
        }

        // Wait for the active writer, but do not dispose a semaphore that callers may
        // still be leaving/entering. SemaphoreSlim owns no OS handle unless requested.
        await _writeLock.WaitAsync().ConfigureAwait(false);
        _writeLock.Release();
        lock (_stateLock)
        {
            _lifetimeCts.Dispose();
        }
    }

    private void StartReadLoop()
    {
        _readLoopTask = Task.Run(ReadLoopAsync);
    }

    private async Task NegotiateCapabilitiesAsync(CancellationToken handshakeToken, CancellationToken callerToken)
    {
        bool requestOob = _options.EnableOutOfBand &&
            Greeting.Capabilities.Any(c => string.Equals(c, "oob", StringComparison.Ordinal));

        Action<Utf8JsonWriter>? writeArgs = requestOob
            ? writer =>
            {
                writer.WriteStartObject("arguments");
                writer.WriteStartArray("enable");
                writer.WriteStringValue("oob");
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            : null;

        try
        {
            _ = await ExecuteCoreAsync("qmp_capabilities", writeArgs, Timeout.InfiniteTimeSpan, handshakeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested && _options.HandshakeTimeout != Timeout.InfiniteTimeSpan)
        {
            throw new TimeoutException($"Timed out waiting for QMP 'qmp_capabilities' response after {_options.HandshakeTimeout}.");
        }
    }

    private async Task<JsonElement> ExecuteCoreAsync(
        string command,
        Action<Utf8JsonWriter>? writeArguments,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!_isConnected)
        {
            throw CreateDisconnectedException();
        }

        string id = $"qmp-{Interlocked.Increment(ref _nextCommandId)}";
        // Validate and serialize before registering: argument/serialization failures
        // must never leave an entry that no response can complete.
        byte[] payload = SerializeCommand(command, id, writeArguments);
        using var timeoutCts = CreateTimeoutCts(timeout, cancellationToken);
        using var operationCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, _lifetimeToken);
        CancellationToken effectiveToken = operationCts.Token;
        var pending = new PendingCommand();
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!_isConnected)
            {
                throw CreateDisconnectedException();
            }

            if (!_pendingCommands.TryAdd(id, pending))
            {
                throw new QmpProtocolException($"Duplicate internal QMP command id '{id}'.");
            }
        }

        try
        {
            await _writeLock.WaitAsync(effectiveToken).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                if (!_isConnected) throw CreateDisconnectedException();
                effectiveToken.ThrowIfCancellationRequested();
                try
                {
                    await _stream.WriteAsync(payload, effectiveToken).ConfigureAwait(false);
                    await _stream.FlushAsync(effectiveToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // A canceled/failed write may have sent a partial JSON frame.
                    // The connection cannot safely carry another command.
                    OnTransportFault(new QmpProtocolException($"Failed to write QMP command '{command}'.", ex));
                    if (ex is OperationCanceledException) throw;
                    throw CreateDisconnectedException();
                }
            }
            finally
            {
                _writeLock.Release();
            }

            // Wait only on caller cancellation/timeout here: OnTransportFault already completes
            // every still-pending command via FailAllPending. Linking _lifetimeToken into WaitAsync
            // would race with a valid response immediately followed by peer EOF (e.g., QMP 'quit').
            QmpRawResponse response = await pending.Completion.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            if (response.Fault is not null) throw response.Fault;
            if (response.ErrorClass is not null)
            {
                throw new QmpCommandException(response.ErrorClass, response.ErrorDescription ?? string.Empty, command);
            }

            return response.ReturnValue;
        }
        catch (OperationCanceledException)
        {
            if (cancellationToken.IsCancellationRequested) throw;
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (timeout != Timeout.InfiniteTimeSpan && timeoutCts.IsCancellationRequested)
                throw new TimeoutException($"QMP command '{command}' timed out after {timeout}.");
            if (!_isConnected) throw CreateDisconnectedException();
            throw;
        }
        finally
        {
            _pendingCommands.TryRemove(id, out _);
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (!_lifetimeCts.IsCancellationRequested)
            {
                ReadOnlyMemory<byte>? line = await _lineReader.ReadLineAsync(_lifetimeCts.Token).ConfigureAwait(false);
                if (line is null)
                {
                    OnTransportFault(new QmpProtocolException("QMP connection closed by peer."));
                    return;
                }

                ReadOnlyMemory<byte> payload = line.Value;
                if (IsWhitespaceOnly(payload.Span))
                {
                    continue;
                }

                await ProcessIncomingMessageAsync(payload, _lifetimeCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            // Clean shutdown initiated by DisposeAsync.
        }
        catch (QmpProtocolException ex)
        {
            OnTransportFault(ex);
        }
        catch (Exception ex)
        {
            OnTransportFault(new QmpProtocolException($"QMP transport read error: {ex.Message}", ex));
        }
        finally
        {
            _isConnected = false;
            _eventChannel.Writer.TryComplete();
        }
    }

    private async ValueTask ProcessIncomingMessageAsync(ReadOnlyMemory<byte> lineBytes, CancellationToken cancellationToken)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(lineBytes);
        }
        catch (JsonException ex)
        {
            throw new QmpProtocolException($"Invalid JSON received on QMP stream: {ex.Message}", ex);
        }

        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new QmpProtocolException($"Expected JSON object on QMP stream, received {root.ValueKind}.");
            }

            // Asynchronous event: { "event": "...", "timestamp": ..., "data": ... }
            if (root.TryGetProperty("event", out JsonElement eventNameProp))
            {
                if (eventNameProp.ValueKind != JsonValueKind.String)
                {
                    throw new QmpProtocolException("QMP event message has non-string 'event' property.");
                }

                QmpTimestamp? timestamp = null;
                if (root.TryGetProperty("timestamp", out JsonElement tsProp) && tsProp.ValueKind == JsonValueKind.Object)
                {
                    long seconds = tsProp.TryGetProperty("seconds", out var secProp) && secProp.TryGetInt64(out var s) ? s : 0;
                    long micros = tsProp.TryGetProperty("microseconds", out var usProp) && usProp.TryGetInt64(out var u) ? u : 0;
                    timestamp = new QmpTimestamp(seconds, micros);
                }

                JsonElement? data = root.TryGetProperty("data", out JsonElement dataProp)
                    ? dataProp.Clone()
                    : null;

                var qmpEvent = new QmpEvent(eventNameProp.GetString()!, timestamp, data);

                if (!_eventChannel.Writer.TryWrite(qmpEvent))
                {
                    await _eventChannel.Writer.WriteAsync(qmpEvent, cancellationToken).ConfigureAwait(false);
                }

                foreach (Delegate handler in EventReceived?.GetInvocationList() ?? [])
                {
                    try
                    {
                        ((Action<QmpEvent>)handler)(qmpEvent);
                    }
                    catch
                    {
                        // Isolate subscriber exceptions so the protocol reader loop remains healthy.
                    }
                }

                return;
            }

            // Correlated command response: { "id": ..., "return": ... } or { "id": ..., "error": { "class": ..., "desc": ... } }
            string? responseId = TryReadId(root);
            if (responseId is null)
            {
                throw new QmpProtocolException("QMP response is missing a valid command id.");
            }

            if (root.TryGetProperty("return", out JsonElement returnProp))
            {
                if (responseId is not null && _pendingCommands.TryRemove(responseId, out PendingCommand? pending))
                {
                    pending.Completion.TrySetResult(QmpRawResponse.Success(returnProp.Clone()));
                }

                return;
            }

            if (root.TryGetProperty("error", out JsonElement errorProp) && errorProp.ValueKind == JsonValueKind.Object)
            {
                string errorClass = errorProp.TryGetProperty("class", out var clsProp) && clsProp.ValueKind == JsonValueKind.String
                    ? clsProp.GetString()!
                    : "GenericError";
                string errorDesc = errorProp.TryGetProperty("desc", out var descProp) && descProp.ValueKind == JsonValueKind.String
                    ? descProp.GetString()!
                    : string.Empty;

                if (responseId is not null && _pendingCommands.TryRemove(responseId, out PendingCommand? pending))
                {
                    pending.Completion.TrySetResult(QmpRawResponse.Error(errorClass, errorDesc));
                    return;
                }

                return;
            }

            throw new QmpProtocolException("Received unrecognized QMP JSON object without 'event', 'return', or 'error'.");
        }
    }

    private void OnTransportFault(Exception exception)
    {
        lock (_stateLock)
        {
            if (_disconnectException is not null) return;
            _isConnected = false;
            _disconnectException = exception;
            FailAllPending(exception);
            _eventChannel.Writer.TryComplete();
            _lifetimeCts.Cancel();
        }
    }

    private void FailAllPending(Exception exception)
    {
        foreach (var kvp in _pendingCommands)
        {
            if (_pendingCommands.TryRemove(kvp.Key, out PendingCommand? pending))
            {
                pending.Completion.TrySetResult(new QmpRawResponse(default, null, null, exception));
            }
        }
    }

    private Exception CreateDisconnectedException()
    {
        return _disconnectException ?? new QmpProtocolException("QMP client is disconnected.");
    }

    private static async Task<QmpGreeting> ReadGreetingAsync(BoundedLineReader reader, CancellationToken cancellationToken)
    {
        while (true)
        {
            ReadOnlyMemory<byte>? line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                throw new QmpProtocolException("QMP stream closed before receiving server greeting.");
            }

            if (IsWhitespaceOnly(line.Value.Span))
            {
                continue;
            }

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(line.Value);
            }
            catch (JsonException ex)
            {
                throw new QmpProtocolException($"Invalid JSON in QMP greeting: {ex.Message}", ex);
            }

            using (doc)
            {
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("QMP", out JsonElement qmpProp) || qmpProp.ValueKind != JsonValueKind.Object)
                {
                    throw new QmpProtocolException("Invalid QMP greeting: expected top-level 'QMP' object.");
                }

                if (!qmpProp.TryGetProperty("version", out JsonElement versionProp) || versionProp.ValueKind != JsonValueKind.Object ||
                    !versionProp.TryGetProperty("qemu", out JsonElement qemuProp) || qemuProp.ValueKind != JsonValueKind.Object ||
                    !versionProp.TryGetProperty("package", out JsonElement packageProp) || packageProp.ValueKind != JsonValueKind.String)
                {
                    throw new QmpProtocolException("Invalid QMP greeting: expected version.qemu and version.package.");
                }

                int major = ReadVersionPart(qemuProp, "major");
                int minor = ReadVersionPart(qemuProp, "minor");
                int micro = ReadVersionPart(qemuProp, "micro");
                var capabilities = new List<string>();
                if (!qmpProp.TryGetProperty("capabilities", out JsonElement capsProp) || capsProp.ValueKind != JsonValueKind.Array)
                    throw new QmpProtocolException("Invalid QMP greeting: expected capabilities array.");
                foreach (JsonElement cap in capsProp.EnumerateArray())
                {
                    if (cap.ValueKind != JsonValueKind.String)
                        throw new QmpProtocolException("Invalid QMP greeting: capabilities must contain strings.");
                    capabilities.Add(cap.GetString()!);
                }

                return new QmpGreeting(new QmpVersion(major, minor, micro, packageProp.GetString()!), capabilities);
            }
        }
    }

    private static int ReadVersionPart(JsonElement version, string name)
    {
        if (!version.TryGetProperty(name, out JsonElement part) || part.ValueKind != JsonValueKind.Number ||
            !part.TryGetInt32(out int value) || value < 0)
            throw new QmpProtocolException($"Invalid QMP greeting: version.qemu.{name} must be a non-negative integer.");
        return value;
    }

    private static byte[] SerializeCommand(string command, string id, Action<Utf8JsonWriter>? writeArguments)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("execute", command);
            writer.WriteString("id", id);
            writeArguments?.Invoke(writer);
            writer.WriteEndObject();
        }

        // Append CRLF line delimiter required by QMP.
        Span<byte> newline = buffer.GetSpan(2);
        newline[0] = (byte)'\r';
        newline[1] = (byte)'\n';
        buffer.Advance(2);

        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteInputEvent(Utf8JsonWriter writer, QmpInputEvent evt)
    {
        writer.WriteStartObject();
        switch (evt)
        {
            case QmpKeyEvent keyEvent:
                writer.WriteString("type", "key");
                writer.WriteStartObject("data");
                writer.WriteBoolean("down", keyEvent.Down);
                writer.WriteStartObject("key");
                if (keyEvent.Key.Kind == QmpKeyValueKind.QCode)
                {
                    writer.WriteString("type", "qcode");
                    writer.WriteString("data", keyEvent.Key.QCode);
                }
                else
                {
                    writer.WriteString("type", "number");
                    writer.WriteNumber("data", keyEvent.Key.Number);
                }

                writer.WriteEndObject();
                writer.WriteEndObject();
                break;

            case QmpButtonEvent buttonEvent:
                writer.WriteString("type", "btn");
                writer.WriteStartObject("data");
                writer.WriteBoolean("down", buttonEvent.Down);
                writer.WriteString("button", buttonEvent.Button switch
                {
                    QmpInputButton.Left => "left",
                    QmpInputButton.Middle => "middle",
                    QmpInputButton.Right => "right",
                    QmpInputButton.WheelUp => "wheel-up",
                    QmpInputButton.WheelDown => "wheel-down",
                    QmpInputButton.Side => "side",
                    QmpInputButton.Extra => "extra",
                    _ => throw new ArgumentOutOfRangeException(nameof(evt), buttonEvent.Button, "Unsupported QMP pointer button."),
                });
                writer.WriteEndObject();
                break;

            case QmpRelEvent relEvent:
                writer.WriteString("type", "rel");
                writer.WriteStartObject("data");
                writer.WriteString("axis", relEvent.Axis == QmpInputAxis.X ? "x" : "y");
                writer.WriteNumber("value", relEvent.Value);
                writer.WriteEndObject();
                break;

            case QmpAbsEvent absEvent:
                writer.WriteString("type", "abs");
                writer.WriteStartObject("data");
                writer.WriteString("axis", absEvent.Axis == QmpInputAxis.X ? "x" : "y");
                writer.WriteNumber("value", absEvent.Value);
                writer.WriteEndObject();
                break;

            default:
                throw new NotSupportedException($"Unsupported QMP input event type '{evt.GetType().FullName}'.");
        }

        writer.WriteEndObject();
    }

    private static string? TryReadId(JsonElement root)
    {
        if (!root.TryGetProperty("id", out JsonElement idProp))
        {
            return null;
        }

        return idProp.ValueKind switch
        {
            JsonValueKind.String => idProp.GetString(),
            JsonValueKind.Number => idProp.GetRawText(),
            _ => null,
        };
    }

    private static bool IsWhitespaceOnly(ReadOnlySpan<byte> span)
    {
        for (int i = 0; i < span.Length; i++)
        {
            if (span[i] is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
            {
                return false;
            }
        }

        return true;
    }

    private static CancellationTokenSource CreateTimeoutCts(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout != Timeout.InfiniteTimeSpan)
        {
            cts.CancelAfter(timeout);
        }

        return cts;
    }

    private sealed class PendingCommand
    {
        public TaskCompletionSource<QmpRawResponse> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly record struct QmpRawResponse(JsonElement ReturnValue, string? ErrorClass, string? ErrorDescription, Exception? Fault = null)
    {
        public static QmpRawResponse Success(JsonElement returnValue) => new(returnValue, null, null);
        public static QmpRawResponse Error(string errorClass, string errorDescription) => new(default, errorClass, errorDescription);
    }
}

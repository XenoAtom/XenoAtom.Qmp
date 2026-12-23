// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XenoAtom.Qmp;

/// <summary>
/// A connection to QEMU that uses its machine protocol (QMP): it runs commands and receives events.
/// </summary>
/// <remarks>
/// <para>All members can be used by several threads at the same time. Each call waits for its own answer, and one that is cancelled or fails does not disturb the others.</para>
/// <para>A method for a command has the name of this command. <see cref="ExecuteAsync(string, JsonObject?, CancellationToken)"/> runs all others.</para>
/// <para>QEMU serves one client at a time on each monitor. Dispose the client, so that the next one can connect.</para>
/// </remarks>
public sealed class QmpClient : IAsyncDisposable
{
    /// <summary>How long the reader goes on after a write has failed. What QEMU has said before its end is already here, so this is only for a stream that never ends.</summary>
    private static readonly TimeSpan s_maxLastAnswers = TimeSpan.FromSeconds(1);

    private readonly Stream _stream;
    private readonly bool _leaveOpen;
    private readonly TimeSpan _commandTimeout;
    private readonly BoundedLineReader _reader;
    private readonly EventQueue _events;
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationToken _stopToken;
    private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _lock = new();

    /// <summary>The calls that wait for their answer, by the number of their command.</summary>
    private readonly Dictionary<string, PendingCommand> _pending = new(StringComparer.Ordinal);
    private readonly Task _reading;
    private long _lastId;

    /// <summary>Why the connection has ended, or <see langword="null"/>.</summary>
    private volatile EndReason? _end;
    private volatile bool _isDisposed;
    private bool _isClosed;

    private QmpClient(Stream stream, bool leaveOpen, QmpClientOptions options, QmpGreeting greeting, BoundedLineReader reader)
    {
        _stream = stream;
        _leaveOpen = leaveOpen;
        _commandTimeout = options.DefaultCommandTimeout;
        _reader = reader;
        _events = new EventQueue(options.EventQueueCapacity, options.MaxMessageBytes);
        _stopToken = _stop.Token;
        Greeting = greeting;
        _reading = Task.Run(ReadAsync);
    }

    /// <summary>
    /// Gets what QEMU has said about itself at the beginning, such as its version.
    /// </summary>
    public QmpGreeting Greeting { get; }

    /// <summary>
    /// Gets a value indicating whether the connection still works, as far as this client knows.
    /// </summary>
    /// <remarks>It never becomes <see langword="true"/> again: connect with a new client.</remarks>
    public bool IsConnected => _end is null && !_isDisposed;

    /// <summary>
    /// Gets the number of events that were dropped, because nobody has read them in time.
    /// </summary>
    /// <seealso cref="QmpClientOptions.EventQueueCapacity"/>
    public long DroppedEventCount => _events.DroppedCount;

    /// <summary>Gets the number of calls that wait for an answer.</summary>
    internal int PendingCommandCount
    {
        get
        {
            lock (_lock) return _pending.Count;
        }
    }

    /// <summary>
    /// Connects to QEMU over a stream that is already open, such as a named pipe, or a connection that QEMU has opened itself.
    /// </summary>
    /// <param name="stream">The stream. It must be able to read and write at the same time, and to cancel both.</param>
    /// <param name="options">The options, or <see langword="null"/> for the default ones.</param>
    /// <param name="leaveOpen"><see langword="true"/> to leave <paramref name="stream"/> open at the end. The client can have read more from it than it needed.</param>
    /// <param name="cancellationToken">Stops to connect.</param>
    /// <returns>The client, which is ready for commands.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be read or written.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    /// <exception cref="TimeoutException">QEMU has not answered within <see cref="QmpClientOptions.ConnectTimeout"/>. It does this when another client is connected.</exception>
    /// <exception cref="QmpCommandException">QEMU refuses to begin.</exception>
    /// <exception cref="QmpConnectionException">The connection has ended.</exception>
    /// <exception cref="QmpProtocolException">The other side does not speak QMP.</exception>
    public static async Task<QmpClient> ConnectAsync(Stream stream, QmpClientOptions? options = null, bool leaveOpen = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead || !stream.CanWrite) throw new ArgumentException("The stream must be readable and writable.", nameof(stream));

        options = options?.Clone() ?? new QmpClientOptions();
        using var time = CreateTimeLimit(options.ConnectTimeout, cancellationToken);
        try
        {
            return await StartAsync(stream, leaveOpen, options, time.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw CreateConnectTimeout(options, exception);
        }
    }

    /// <summary>
    /// Connects to QEMU at an address.
    /// </summary>
    /// <param name="endPoint">An <see cref="IPEndPoint"/>, a <see cref="DnsEndPoint"/> or a <see cref="UnixDomainSocketEndPoint"/>.</param>
    /// <param name="options">The options, or <see langword="null"/> for the default ones.</param>
    /// <param name="cancellationToken">Stops to connect.</param>
    /// <returns>The client, which is ready for commands.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endPoint"/> is <see langword="null"/>.</exception>
    /// <exception cref="NotSupportedException"><paramref name="endPoint"/> is of another type.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    /// <exception cref="TimeoutException">QEMU has not answered within <see cref="QmpClientOptions.ConnectTimeout"/>. It does this when another client is connected.</exception>
    /// <exception cref="QmpCommandException">QEMU refuses to begin.</exception>
    /// <exception cref="QmpConnectionException">Nobody listens there, or the connection has ended. A QEMU that has just started needs a moment before it listens.</exception>
    /// <exception cref="QmpProtocolException">The other side does not speak QMP.</exception>
    public static async Task<QmpClient> ConnectAsync(EndPoint endPoint, QmpClientOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(endPoint);
        options = options?.Clone() ?? new QmpClientOptions();
        var socket = endPoint switch
        {
            UnixDomainSocketEndPoint => new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified),
            IPEndPoint ip => new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true },
            DnsEndPoint => new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true },
            _ => throw new NotSupportedException($"An address of the type {endPoint.GetType()} is not supported."),
        };

        using var time = CreateTimeLimit(options.ConnectTimeout, cancellationToken);
        try
        {
            await socket.ConnectAsync(endPoint, time.Token).ConfigureAwait(false);
            return await StartAsync(new NetworkStream(socket, ownsSocket: true), leaveOpen: false, options, time.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            socket.Dispose();
            switch (exception)
            {
                case OperationCanceledException when !cancellationToken.IsCancellationRequested:
                    throw CreateConnectTimeout(options, exception);
                case SocketException:
                    var address = endPoint is DnsEndPoint dns ? $"{dns.Host}:{dns.Port}" : endPoint.ToString();
                    throw new QmpConnectionException($"There is no connection to QEMU at {address}: {exception.Message}", exception);
                default:
                    throw;
            }
        }
    }

    /// <summary>
    /// Connects to QEMU at a TCP port.
    /// </summary>
    /// <param name="host">The name or the IP address of the computer on which QEMU runs.</param>
    /// <param name="port">The port.</param>
    /// <param name="options">The options, or <see langword="null"/> for the default ones.</param>
    /// <param name="cancellationToken">Stops to connect.</param>
    /// <returns>The client, which is ready for commands.</returns>
    /// <exception cref="ArgumentException"><paramref name="host"/> is <see langword="null"/> or empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="port"/> is not between 1 and 65535.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    /// <exception cref="TimeoutException">QEMU has not answered within <see cref="QmpClientOptions.ConnectTimeout"/>. It does this when another client is connected.</exception>
    /// <exception cref="QmpCommandException">QEMU refuses to begin.</exception>
    /// <exception cref="QmpConnectionException">Nobody listens there, or the connection has ended. A QEMU that has just started needs a moment before it listens.</exception>
    /// <exception cref="QmpProtocolException">The other side does not speak QMP.</exception>
    public static Task<QmpClient> ConnectTcpAsync(string host, int port, QmpClientOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port), port, "A TCP port is between 1 and 65535.");
        return ConnectAsync(IPAddress.TryParse(host, out var address) ? new IPEndPoint(address, port) : new DnsEndPoint(host, port), options, cancellationToken);
    }

    /// <summary>
    /// Connects to QEMU at a Unix domain socket.
    /// </summary>
    /// <param name="socketPath">The path of the socket. Linux allows 107 bytes for it.</param>
    /// <param name="options">The options, or <see langword="null"/> for the default ones.</param>
    /// <param name="cancellationToken">Stops to connect.</param>
    /// <returns>The client, which is ready for commands.</returns>
    /// <exception cref="ArgumentException"><paramref name="socketPath"/> is <see langword="null"/>, empty or too long.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    /// <exception cref="TimeoutException">QEMU has not answered within <see cref="QmpClientOptions.ConnectTimeout"/>. It does this when another client is connected.</exception>
    /// <exception cref="QmpCommandException">QEMU refuses to begin.</exception>
    /// <exception cref="QmpConnectionException">Nobody listens there, or the connection has ended. A QEMU that has just started needs a moment before it listens.</exception>
    /// <exception cref="QmpProtocolException">The other side does not speak QMP.</exception>
    public static Task<QmpClient> ConnectUnixAsync(string socketPath, QmpClientOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(socketPath);
        return ConnectAsync(new UnixDomainSocketEndPoint(socketPath), options, cancellationToken);
    }

    /// <summary>
    /// Reads the events of QEMU, until the connection ends.
    /// </summary>
    /// <param name="cancellationToken">Stops to read. The events that follow wait for the next reader.</param>
    /// <returns>The events in their order, beginning with those that have come since the connection or since the last reader.</returns>
    /// <remarks>
    /// <para>There is one reader at a time, so that no event goes to the wrong one. A program that needs the events in several places passes them on.</para>
    /// <para>Events wait in a queue with a limit. When it is full, the oldest ones are dropped: see <see cref="DroppedEventCount"/>.</para>
    /// <para>The loop ends without an exception when QEMU ends, when the connection breaks, or when the client is disposed.</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">Another reader has not ended yet.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    /// <exception cref="QmpProtocolException">The connection has ended because of something that is not QMP. The events before it come first.</exception>
    public IAsyncEnumerable<QmpEvent> ReadEventsAsync(CancellationToken cancellationToken = default) => _events.ReadAsync(cancellationToken);

    /// <summary>
    /// Runs a command without arguments.
    /// </summary>
    /// <param name="command">The name of the command, such as <c>query-block</c>.</param>
    /// <param name="cancellationToken">Stops to wait. A command that was already sent is still run.</param>
    /// <returns>The result. Its form depends on the command, and most of those that only do something have an empty object.</returns>
    /// <exception cref="ArgumentException"><paramref name="command"/> is <see langword="null"/> or empty, or a text has a character that QEMU cannot read (a Unicode noncharacter, such as U+FFFF).</exception>
    /// <inheritdoc cref="QueryStatusAsync" path="/exception"/>
    public Task<JsonElement> ExecuteAsync(string command, CancellationToken cancellationToken = default)
        => SendAsync(command, writeArguments: null, _commandTimeout, cancellationToken);

    /// <summary>
    /// Runs a command.
    /// </summary>
    /// <param name="command">The name of the command, such as <c>set_link</c>.</param>
    /// <param name="arguments">The arguments, such as <c>new JsonObject { ["name"] = "net0", ["up"] = false }</c>, or <see langword="null"/> for none.</param>
    /// <param name="cancellationToken">Stops to wait. A command that was already sent is still run.</param>
    /// <returns>The result. Its form depends on the command, and most of those that only do something have an empty object.</returns>
    /// <exception cref="ArgumentException"><paramref name="command"/> is <see langword="null"/> or empty, or a text has a character that QEMU cannot read (a Unicode noncharacter, such as U+FFFF).</exception>
    /// <inheritdoc cref="QueryStatusAsync" path="/exception"/>
    public Task<JsonElement> ExecuteAsync(string command, JsonObject? arguments, CancellationToken cancellationToken = default)
        => ExecuteAsync(command, arguments, _commandTimeout, cancellationToken);

    /// <summary>
    /// Runs a command that needs more or less time than others.
    /// </summary>
    /// <param name="command">The name of the command, such as <c>human-monitor-command</c>.</param>
    /// <param name="arguments">The arguments, or <see langword="null"/> for none.</param>
    /// <param name="timeout">How long to wait for the answer, instead of <see cref="QmpClientOptions.DefaultCommandTimeout"/>. <see cref="Timeout.InfiniteTimeSpan"/> waits until the connection ends.</param>
    /// <param name="cancellationToken">Stops to wait. A command that was already sent is still run.</param>
    /// <returns>The result. Its form depends on the command, and most of those that only do something have an empty object.</returns>
    /// <exception cref="ArgumentException"><paramref name="command"/> is <see langword="null"/> or empty, or a text has a character that QEMU cannot read (a Unicode noncharacter, such as U+FFFF).</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is not positive.</exception>
    /// <inheritdoc cref="QueryStatusAsync" path="/exception"/>
    public Task<JsonElement> ExecuteAsync(string command, JsonObject? arguments, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        QmpClientOptions.CheckTimeout(timeout, nameof(timeout));
        return SendAsync(command, arguments is null ? null : writer =>
        {
            writer.WritePropertyName("arguments"u8);
            arguments.WriteTo(writer);
        }, timeout, cancellationToken);
    }

    /// <summary>
    /// Runs a command with arguments that are JSON already, for example from <see cref="JsonSerializer"/>.
    /// </summary>
    /// <param name="command">The name of the command, such as <c>set_link</c>.</param>
    /// <param name="arguments">The arguments, which are a JSON object.</param>
    /// <param name="cancellationToken">Stops to wait. A command that was already sent is still run.</param>
    /// <returns>The result. Its form depends on the command, and most of those that only do something have an empty object.</returns>
    /// <exception cref="ArgumentException"><paramref name="command"/> is <see langword="null"/> or empty, <paramref name="arguments"/> is no object, or a text has a character that QEMU cannot read (a Unicode noncharacter, such as U+FFFF).</exception>
    /// <inheritdoc cref="QueryStatusAsync" path="/exception"/>
    public Task<JsonElement> ExecuteAsync(string command, JsonElement arguments, CancellationToken cancellationToken = default)
    {
        if (arguments.ValueKind != JsonValueKind.Object) throw new ArgumentException($"The arguments of a command are a JSON object, and not {arguments.ValueKind}.", nameof(arguments));
        return SendAsync(command, writer =>
        {
            writer.WritePropertyName("arguments"u8);
            arguments.WriteTo(writer);
        }, _commandTimeout, cancellationToken);
    }

    /// <summary>
    /// Asks whether the virtual machine runs (<c>query-status</c>).
    /// </summary>
    /// <param name="cancellationToken">Stops to wait.</param>
    /// <returns>The state of the machine.</returns>
    /// <exception cref="ObjectDisposedException">The client is disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    /// <exception cref="TimeoutException">There was no answer in time. QEMU can still run the command.</exception>
    /// <exception cref="QmpCommandException">QEMU refuses the command, or it has failed.</exception>
    /// <exception cref="QmpConnectionException">The connection has ended. Nobody knows whether QEMU has run the command.</exception>
    /// <exception cref="QmpProtocolException">QEMU has sent something that is not QMP, or more than <see cref="QmpClientOptions.MaxMessageBytes"/>. This ends the connection.</exception>
    public async Task<QmpVmStatus> QueryStatusAsync(CancellationToken cancellationToken = default)
        => QmpVmStatus.Read(await SendAsync("query-status", writeArguments: null, _commandTimeout, cancellationToken, static result => QmpVmStatus.Read(result)).ConfigureAwait(false));

    /// <summary>
    /// Asks which commands this QEMU has (<c>query-commands</c>).
    /// </summary>
    /// <param name="cancellationToken">Stops to wait.</param>
    /// <returns>The names of the commands.</returns>
    /// <inheritdoc cref="QueryStatusAsync" path="/exception"/>
    public async Task<IReadOnlyList<string>> QueryCommandsAsync(CancellationToken cancellationToken = default)
        => QmpMessage.ReadCommandNames(await SendAsync("query-commands", writeArguments: null, _commandTimeout, cancellationToken, static result => QmpMessage.ReadCommandNames(result)).ConfigureAwait(false));

    /// <summary>
    /// Asks for the description of all commands, events and types of this QEMU (<c>query-qmp-schema</c>).
    /// </summary>
    /// <param name="cancellationToken">Stops to wait.</param>
    /// <returns>A JSON array with the types. The names of most types are numbers, and only those of commands, events and members are stable.</returns>
    /// <inheritdoc cref="QueryStatusAsync" path="/exception"/>
    public Task<JsonElement> QueryQmpSchemaAsync(CancellationToken cancellationToken = default) => ExecuteAsync("query-qmp-schema", cancellationToken);

    /// <summary>
    /// Restarts the virtual machine at once, like its reset button (<c>system_reset</c>). What the guest has not written to its disk is lost.
    /// </summary>
    /// <param name="cancellationToken">Stops to wait. A command that was already sent is still run.</param>
    /// <returns>A task that ends when QEMU has accepted the command. The event <c>RESET</c> tells that it was done.</returns>
    /// <inheritdoc cref="QueryStatusAsync" path="/exception"/>
    public Task SystemResetAsync(CancellationToken cancellationToken = default) => ExecuteAsync("system_reset", cancellationToken);

    /// <summary>
    /// Presses the power button of the virtual machine (<c>system_powerdown</c>). The guest decides what it does, and one that does not look at the button goes on.
    /// </summary>
    /// <param name="cancellationToken">Stops to wait. A command that was already sent is still run.</param>
    /// <returns>A task that ends when the button is pressed. The event <c>SHUTDOWN</c> tells that the guest has switched the machine off.</returns>
    /// <inheritdoc cref="QueryStatusAsync" path="/exception"/>
    public Task SystemPowerdownAsync(CancellationToken cancellationToken = default) => ExecuteAsync("system_powerdown", cancellationToken);

    /// <summary>
    /// Pauses the virtual machine (<c>stop</c>). It ends neither QEMU nor this client.
    /// </summary>
    /// <param name="cancellationToken">Stops to wait. A command that was already sent is still run.</param>
    /// <returns>A task that ends when the machine is paused.</returns>
    /// <seealso cref="ContAsync"/>
    /// <inheritdoc cref="QueryStatusAsync" path="/exception"/>
    public Task StopAsync(CancellationToken cancellationToken = default) => ExecuteAsync("stop", cancellationToken);

    /// <summary>
    /// Lets a paused virtual machine go on (<c>cont</c>).
    /// </summary>
    /// <param name="cancellationToken">Stops to wait. A command that was already sent is still run.</param>
    /// <returns>A task that ends when the machine runs.</returns>
    /// <seealso cref="StopAsync"/>
    /// <inheritdoc cref="QueryStatusAsync" path="/exception"/>
    public Task ContAsync(CancellationToken cancellationToken = default) => ExecuteAsync("cont", cancellationToken);

    /// <summary>
    /// Ends QEMU at once (<c>quit</c>). For the guest, this is like pulling the plug.
    /// </summary>
    /// <param name="cancellationToken">Stops to wait. A command that was already sent is still run.</param>
    /// <returns>A task that ends when QEMU has accepted the command, or when the connection ends: QEMU does not promise an answer. Its process can run for another moment.</returns>
    /// <exception cref="ObjectDisposedException">The client is disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    /// <exception cref="TimeoutException">There was no answer in time. QEMU can still run the command.</exception>
    /// <exception cref="QmpCommandException">QEMU refuses the command, or it has failed.</exception>
    /// <exception cref="QmpConnectionException">The connection had ended before.</exception>
    /// <exception cref="QmpProtocolException">QEMU has sent something that is not QMP, or more than <see cref="QmpClientOptions.MaxMessageBytes"/>. This ends the connection.</exception>
    public async Task QuitAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock) ThrowIfEnded();
        try
        {
            await ExecuteAsync("quit", cancellationToken).ConfigureAwait(false);
        }
        catch (QmpConnectionException)
        {
        }
    }

    /// <summary>
    /// Lets QEMU write a picture of the screen to a file (<c>screendump</c>).
    /// </summary>
    /// <param name="filename">The path of the file on the computer on which QEMU runs. One that is not complete begins at the working directory of QEMU. A file that exists is replaced.</param>
    /// <param name="format">The format, or <see langword="null"/> for the one of QEMU, which is <see cref="QmpImageFormat.Ppm"/>.</param>
    /// <param name="device">The ID of the display device, or <see langword="null"/> for the first screen.</param>
    /// <param name="head">The number of the screen of <paramref name="device"/>, or <see langword="null"/> for its first one.</param>
    /// <param name="cancellationToken">Stops to wait. A command that was already sent is still run.</param>
    /// <returns>A task that ends when the file is complete.</returns>
    /// <remarks>A QEMU that was built without PNG refuses it with a <see cref="QmpCommandException"/>. Ask for <see cref="QmpImageFormat.Ppm"/> then, and use <see cref="PpmToPngConverter"/>.</remarks>
    /// <exception cref="ArgumentException"><paramref name="filename"/> is <see langword="null"/> or empty, there is a <paramref name="head"/> without a <paramref name="device"/>, or a text has a character that QEMU cannot read.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="format"/> is unknown, or <paramref name="head"/> is negative.</exception>
    /// <inheritdoc cref="QueryStatusAsync" path="/exception"/>
    public Task ScreendumpAsync(string filename, QmpImageFormat? format = null, string? device = null, int? head = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filename);
        CheckHead(device, head);
        var formatName = format switch
        {
            null => null,
            QmpImageFormat.Ppm => "ppm",
            QmpImageFormat.Png => "png",
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, "The format is unknown."),
        };
        return SendAsync("screendump", writer =>
        {
            writer.WriteStartObject("arguments"u8);
            writer.WriteString("filename"u8, filename);
            WriteScreen(writer, device, head);
            if (formatName is not null) writer.WriteString("format"u8, formatName);
            writer.WriteEndObject();
        }, _commandTimeout, cancellationToken);
    }

    /// <summary>
    /// Presses keys and buttons and moves the pointer (<c>input-send-event</c>). The guest sees all events of one call together.
    /// </summary>
    /// <param name="events">The events in their order, such as those of <see cref="QmpKeyMapper"/>.</param>
    /// <param name="device">The ID of the display device to which the keyboard or the mouse belongs, for a machine with several of them. Usually <see langword="null"/>.</param>
    /// <param name="head">The number of the screen of <paramref name="device"/>, or <see langword="null"/> for its first one.</param>
    /// <param name="cancellationToken">Stops to wait. A command that was already sent is still run.</param>
    /// <returns>A task that ends when QEMU has given the events to the devices. The guest reads them later.</returns>
    /// <remarks>
    /// <para>A PS/2 or USB keyboard keeps only about 16 events until the guest has read them, and QEMU drops the others without an error. Send a long text in small parts, with a pause between them.</para>
    /// <para>A key or a button that is pressed stays pressed until an event releases it.</para>
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="events"/> is empty or has a <see langword="null"/>, there is a <paramref name="head"/> without a <paramref name="device"/>, or a text has a character that QEMU cannot read.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="head"/> is negative.</exception>
    /// <exception cref="ObjectDisposedException">The client is disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    /// <exception cref="TimeoutException">There was no answer in time. QEMU can still run the command.</exception>
    /// <exception cref="QmpCommandException">The machine is paused, it has no such device, or a key is unknown.</exception>
    /// <exception cref="QmpConnectionException">The connection has ended. Nobody knows whether QEMU has run the command.</exception>
    /// <exception cref="QmpProtocolException">QEMU has sent something that is not QMP, or more than <see cref="QmpClientOptions.MaxMessageBytes"/>. This ends the connection.</exception>
    public Task SendInputEventsAsync(ReadOnlySpan<QmpInputEvent> events, string? device = null, int? head = null, CancellationToken cancellationToken = default)
    {
        if (events.IsEmpty) throw new ArgumentException("There is no event.", nameof(events));
        CheckHead(device, head);
        var all = events.ToArray();
        if (Array.IndexOf(all, null) is >= 0 and var index) throw new ArgumentException($"The event {index} is null.", nameof(events));
        return SendAsync("input-send-event", writer =>
        {
            writer.WriteStartObject("arguments"u8);
            WriteScreen(writer, device, head);
            writer.WriteStartArray("events"u8);
            foreach (var item in all) item.Write(writer);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }, _commandTimeout, cancellationToken);
    }

    /// <summary>
    /// Ends the connection. The virtual machine goes on.
    /// </summary>
    /// <returns>A task that ends when nobody uses the stream any more. Every call does this, also when another one was first.</returns>
    /// <remarks>Calls that wait for an answer end with an <see cref="ObjectDisposedException"/>, and the loop of <see cref="ReadEventsAsync"/> ends.</remarks>
    public async ValueTask DisposeAsync()
    {
        bool isFirst;
        lock (_lock)
        {
            isFirst = !_isDisposed;
            _isDisposed = true;
            EndPending(static () => new ObjectDisposedException(typeof(QmpClient).FullName));
        }

        if (!isFirst)
        {
            await _disposed.Task.ConfigureAwait(false);
            return;
        }

        try
        {
            // Not Cancel(), which would run in here what waits for the stream.
            await _stop.CancelAsync().ConfigureAwait(false);
            await CloseStreamAsync().ConfigureAwait(false); // For a stream that cannot cancel
            await _reading.ConfigureAwait(false);

            // The last message can still be on its way. The semaphore itself needs no disposal, and calls that come too late still look at it.
            await _writing.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            _stop.Dispose();
            _writing.Release();
        }
        finally
        {
            _disposed.TrySetResult();
        }
    }

    /// <summary>Reads the greeting and begins.</summary>
    private static async Task<QmpClient> StartAsync(Stream stream, bool leaveOpen, QmpClientOptions options, CancellationToken cancellationToken)
    {
        QmpClient? client = null;
        try
        {
            var reader = new BoundedLineReader(stream, options.MaxMessageBytes);
            ReadOnlyMemory<byte> line;
            do line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) ?? throw new QmpConnectionException("QEMU has ended the connection before its greeting.");
            while (QmpMessage.IsBlank(line.Span));

            client = new QmpClient(stream, leaveOpen, options, QmpMessage.ReadGreeting(line), reader);
            await client.SendAsync("qmp_capabilities", writeArguments: null, Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch (Exception exception)
        {
            if (client is not null)
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
            else if (!leaveOpen)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
            if (exception is OperationCanceledException or QmpException) throw;
            throw new QmpConnectionException($"The connection to QEMU has failed: {exception.Message}", exception);
        }
    }

    /// <summary>Sends a command and waits for its answer.</summary>
    /// <param name="command">The name of the command.</param>
    /// <param name="writeArguments">Writes the arguments, or <see langword="null"/>.</param>
    /// <param name="timeout">How long to wait.</param>
    /// <param name="cancellationToken">Stops to wait.</param>
    /// <param name="checkResult">Throws a <see cref="QmpProtocolException"/> when the result has the wrong form. The reader calls it, so that this ends the connection like everything else that is not QMP.</param>
    private Task<JsonElement> SendAsync(string command, Action<Utf8JsonWriter>? writeArguments, TimeSpan timeout, CancellationToken cancellationToken, Action<JsonElement>? checkResult = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        var id = $"qmp-{Interlocked.Increment(ref _lastId)}";
        return SendAsync(new PendingCommand(command, checkResult), id, QmpMessage.WriteCommand(command, id, writeArguments), timeout, cancellationToken);
    }

    private async Task<JsonElement> SendAsync(PendingCommand pending, string id, byte[] message, TimeSpan timeout, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            ThrowIfEnded();
            _pending.Add(id, pending);
        }

        using var time = CreateTimeLimit(timeout, cancellationToken);
        try
        {
            // It never fails. When it cannot write, the connection ends, and the call with it.
            _ = WriteAsync(id, message, time.Token);
            var answer = await pending.Answer.Task.WaitAsync(time.Token).ConfigureAwait(false);
            return answer.Error is null ? answer.Result : throw answer.Error;
        }
        catch (OperationCanceledException exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException($"QEMU has not answered '{pending.Command}' within {timeout.TotalSeconds:0.###} s.", exception);
        }
        finally
        {
            lock (_lock) _pending.Remove(id);
        }
    }

    /// <summary>
    /// Writes a message when it is its turn. One whose call has ended by then is left out. After its first byte, the end of the call does not stop it: half of a message would end the connection for all others.
    /// </summary>
    private async Task WriteAsync(string id, byte[] message, CancellationToken cancellationToken)
    {
        try
        {
            await _writing.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            lock (_lock)
            {
                if (_end is not null || !_pending.ContainsKey(id)) return;
            }
            await _stream.WriteAsync(message, _stopToken).ConfigureAwait(false);
            await _stream.FlushAsync(_stopToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // Nothing can follow half of a message. But the reader goes on until its end: QEMU can have answered other calls before it ended.
            lock (_lock) _end ??= new EndReason($"The connection to QEMU is broken: {exception.Message}", exception);
            _stop.CancelAfter(s_maxLastAnswers);
        }
        finally
        {
            _writing.Release();
        }
    }

    /// <summary>Receives messages until the connection ends, and then ends all that waits for one.</summary>
    private async Task ReadAsync()
    {
        EndReason reason;
        try
        {
            while (await _reader.ReadLineAsync(_stopToken).ConfigureAwait(false) is { } line)
            {
                if (!QmpMessage.IsBlank(line.Span)) Receive(line);
            }
            reason = new EndReason("QEMU has ended the connection.");
        }
        catch (QmpException exception)
        {
            reason = new EndReason(exception.Message, exception.InnerException, exception is QmpProtocolException);
        }
        catch (Exception exception)
        {
            reason = new EndReason($"The connection to QEMU is broken: {exception.Message}", exception);
        }

        lock (_lock)
        {
            reason = _end ??= reason;
            EndPending(reason.CreateException);
        }
        _events.Complete(reason.IsProtocolFault ? reason.CreateException() : null);

        // QEMU accepts the next client only when this one has gone.
        await _stop.CancelAsync().ConfigureAwait(false);
        await CloseStreamAsync().ConfigureAwait(false);
    }

    private void Receive(ReadOnlyMemory<byte> line)
    {
        using var document = QmpMessage.Parse(line);
        var message = document.RootElement;
        if (message.TryGetProperty("event"u8, out _))
        {
            _events.Add(QmpEvent.Read(message), line.Length);
            return;
        }

        var hasResult = message.TryGetProperty("return"u8, out var result);
        if (!hasResult && !message.TryGetProperty("error"u8, out result)) throw new QmpProtocolException("QEMU has sent a message that is neither an event nor an answer.");
        if (message.TryGetString("id"u8) is not { } id)
        {
            // Each command has a number, but QEMU does not know it when it cannot read the command.
            throw new QmpProtocolException(hasResult ? "QEMU has sent an answer without the number of its command." : $"QEMU could not read a command: {result.TryGetString("desc"u8)}");
        }

        var errorClass = result.TryGetString("class"u8);
        var description = result.TryGetString("desc"u8);
        if (!hasResult && (errorClass is null || description is null)) throw new QmpProtocolException("QEMU has sent an error without its class or its description.");

        // A command that is not there any more was cancelled. The others stay until their call removes them, so that a fault in here ends this call, too.
        PendingCommand? pending;
        lock (_lock) _pending.TryGetValue(id, out pending);
        if (pending is null) return;
        if (hasResult) pending.CheckResult?.Invoke(result);
        pending.Answer.TrySetResult(hasResult ? new Answer(result.Clone(), Error: null) : new Answer(default, new QmpCommandException(errorClass!, description!, pending.Command)));
    }

    /// <summary>Ends the calls that wait, each one with an exception of its own. The caller has the lock.</summary>
    private void EndPending(Func<Exception> createException)
    {
        foreach (var pending in _pending.Values) pending.Answer.TrySetResult(new Answer(default, createException()));
        _pending.Clear();
    }

    /// <summary>Checks that a call can begin. The caller has the lock.</summary>
    private void ThrowIfEnded()
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        if (_end is { } reason) throw reason.CreateException();
    }

    private async Task CloseStreamAsync()
    {
        if (_leaveOpen || Interlocked.Exchange(ref _isClosed, true)) return;
        try
        {
            await _stream.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // It ends anyway, and there is nothing that somebody could do.
        }
    }

    private static void WriteScreen(Utf8JsonWriter writer, string? device, int? head)
    {
        if (device is not null) writer.WriteString("device"u8, device);
        if (head is { } number) writer.WriteNumber("head"u8, number);
    }

    private static void CheckHead(string? device, int? head)
    {
        if (head is null) return;
        ArgumentOutOfRangeException.ThrowIfNegative(head.GetValueOrDefault(), nameof(head));
        if (device is null) throw new ArgumentException("The number of a screen needs its device.", nameof(head));
    }

    private static CancellationTokenSource CreateTimeLimit(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        source.CancelAfter(timeout);
        return source;
    }

    private static TimeoutException CreateConnectTimeout(QmpClientOptions options, Exception exception)
        => new($"QEMU has not answered within {options.ConnectTimeout.TotalSeconds:0.###} s. It serves one client at a time, so another program can be connected.", exception);

    private sealed class PendingCommand(string command, Action<JsonElement>? checkResult)
    {
        public string Command => command;

        public Action<JsonElement>? CheckResult => checkResult;

        /// <summary>Gets the answer. An error is a normal value here: nobody looks at it when the call was cancelled at the same time.</summary>
        public TaskCompletionSource<Answer> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly record struct Answer(JsonElement Result, Exception? Error);

    private sealed record EndReason(string Message, Exception? Cause = null, bool IsProtocolFault = false)
    {
        public QmpException CreateException() => IsProtocolFault ? new QmpProtocolException(Message, Cause) : new QmpConnectionException(Message, Cause);
    }
}

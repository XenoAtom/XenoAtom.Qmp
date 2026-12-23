// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace XenoAtom.Qmp.Tests;

internal sealed class MockQmpServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Func<MockQmpConnection, string, string?, JsonElement?, CancellationToken, Task> _handler;
    private readonly Task _acceptTask;
    private readonly ConcurrentBag<Task> _clients = [];
    private readonly bool _negotiateCapabilities;

    public MockQmpServer(
        Func<MockQmpConnection, string, string?, JsonElement?, CancellationToken, Task> handler,
        string? greetingJson = null,
        int writeChunkSize = 0,
        bool negotiateCapabilities = true)
    {
        _handler = handler;
        GreetingJson = greetingJson ?? """{"QMP": {"version": {"qemu": {"micro": 0, "minor": 0, "major": 11}, "package": "mock-qemu"}, "capabilities": ["oob"]}}""";
        WriteChunkSize = writeChunkSize;
        _negotiateCapabilities = negotiateCapabilities;

        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        EndPoint = (IPEndPoint)_listener.LocalEndpoint;
        _acceptTask = Task.Run(AcceptLoopAsync);
    }

    public IPEndPoint EndPoint { get; }

    public string GreetingJson { get; }

    public int WriteChunkSize { get; }

    public bool CapabilitiesNegotiated { get; private set; }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                _clients.Add(HandleClientAsync(client));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task HandleClientAsync(TcpClient tcpClient)
    {
        using (tcpClient)
        await using (NetworkStream stream = tcpClient.GetStream())
        {
            var connection = new MockQmpConnection(stream, WriteChunkSize);
            try
            {
                if (!string.IsNullOrEmpty(GreetingJson))
                {
                    await connection.SendRawLineAsync(GreetingJson, _cts.Token).ConfigureAwait(false);
                }

                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
                while (!_cts.IsCancellationRequested)
                {
                    string? line = await reader.ReadLineAsync(_cts.Token).ConfigureAwait(false);
                    if (line is null)
                    {
                        break;
                    }

                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    using JsonDocument doc = JsonDocument.Parse(line);
                    JsonElement root = doc.RootElement;
                    string command = root.GetProperty("execute").GetString()!;
                    string? id = root.TryGetProperty("id", out JsonElement idProp)
                        ? (idProp.ValueKind == JsonValueKind.String ? idProp.GetString() : idProp.GetRawText())
                        : null;
                    JsonElement? args = root.TryGetProperty("arguments", out JsonElement argsProp)
                        ? argsProp.Clone()
                        : null;

                    if (command == "qmp_capabilities" && _negotiateCapabilities)
                    {
                        CapabilitiesNegotiated = true;
                        await connection.SendReturnAsync(id, "{}", _cts.Token).ConfigureAwait(false);
                        continue;
                    }

                    await _handler(connection, command, id, args, _cts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (IOException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        try
        {
            await _acceptTask.ConfigureAwait(false);
        }
        catch
        {
        }

        try
        {
            await Task.WhenAll(_clients).ConfigureAwait(false);
        }
        finally
        {
            _cts.Dispose();
        }
    }
}

internal sealed class MockQmpConnection(NetworkStream stream, int writeChunkSize)
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public NetworkStream Stream => stream;

    public async Task SendRawBytesAsync(byte[] bytes, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (writeChunkSize <= 0)
            {
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                for (int offset = 0; offset < bytes.Length; offset += writeChunkSize)
                {
                    int len = Math.Min(writeChunkSize, bytes.Length - offset);
                    await stream.WriteAsync(bytes.AsMemory(offset, len), cancellationToken).ConfigureAwait(false);
                    await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public Task SendRawLineAsync(string jsonLine, CancellationToken cancellationToken)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(jsonLine + "\r\n");
        return SendRawBytesAsync(bytes, cancellationToken);
    }

    public Task SendReturnAsync(string? id, string returnJson, CancellationToken cancellationToken)
    {
        string idPart = id is not null ? $"\"id\": {JsonSerializer.Serialize(id)}, " : string.Empty;
        return SendRawLineAsync($"{{{idPart}\"return\": {returnJson}}}", cancellationToken);
    }

    public Task SendErrorAsync(string? id, string errorClass, string desc, CancellationToken cancellationToken)
    {
        string idPart = id is not null ? $"\"id\": {JsonSerializer.Serialize(id)}, " : string.Empty;
        return SendRawLineAsync(
            $"{{{idPart}\"error\": {{\"class\": {JsonSerializer.Serialize(errorClass)}, \"desc\": {JsonSerializer.Serialize(desc)}}}}}",
            cancellationToken);
    }

    public Task SendEventAsync(string eventName, string? dataJson, CancellationToken cancellationToken)
    {
        string dataPart = dataJson is not null ? $", \"data\": {dataJson}" : string.Empty;
        return SendRawLineAsync(
            $"{{\"event\": {JsonSerializer.Serialize(eventName)}, \"timestamp\": {{\"seconds\": 1700000000, \"microseconds\": 123456}}{dataPart}}}",
            cancellationToken);
    }

    public void CloseAbruptly()
    {
        stream.Close();
    }
}

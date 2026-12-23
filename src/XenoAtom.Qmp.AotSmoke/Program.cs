// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using XenoAtom.Qmp;

using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
using var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
Task server = ServeAsync(listener, cts.Token);
await using (var client = await QmpClient.ConnectAsync(listener.LocalEndpoint, cancellationToken: cts.Token))
{
    if (JsonSerializer.IsReflectionEnabledByDefault) throw new InvalidOperationException("Reflection must be disabled.");
    if (string.IsNullOrEmpty(JsonSerializer.Serialize(client.Greeting, QmpJsonContext.Default.QmpGreeting)))
        throw new InvalidOperationException("Greeting serialization failed.");
    QmpVmStatus status = await client.QueryStatusAsync(cts.Token);
    if (!status.Running || status.Status != "running") throw new InvalidOperationException("Invalid status.");
    var commands = await client.QueryCommandsAsync(cts.Token);
    if (commands.Count != 1 || commands[0].Name != "query-status") throw new InvalidOperationException("Invalid commands.");
    await client.SendInputEventsAsync(QmpKeyMapper.FromAsciiText("A!"), cancellationToken: cts.Token);
    byte[] png = PpmToPngConverter.Convert("P6 1 1 255\nabc"u8);
    if (!PpmToPngConverter.TryReadPngDimensions(png, out int width, out int height) || width != 1 || height != 1)
        throw new InvalidOperationException("Invalid PNG.");
}
await server;
Console.WriteLine("NativeAOT QMP smoke passed (reflection disabled).");

static async Task ServeAsync(TcpListener listener, CancellationToken token)
{
    using TcpClient peer = await listener.AcceptTcpClientAsync(token);
    await using NetworkStream stream = peer.GetStream();
    using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
    using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
    await writer.WriteLineAsync("""{"QMP":{"version":{"qemu":{"major":11,"minor":0,"micro":0},"package":"aot-smoke"},"capabilities":[]}}""");
    for (int i = 0; i < 4; i++)
    {
        string line = await reader.ReadLineAsync(token) ?? throw new EndOfStreamException();
        using JsonDocument doc = JsonDocument.Parse(line);
        string result = doc.RootElement.GetProperty("execute").GetString() switch
        {
            "query-status" => """{"running":true,"status":"running"}""",
            "query-commands" => """[{"name":"query-status"}]""",
            _ => "{}",
        };
        await writer.WriteLineAsync($"{{\"id\":{doc.RootElement.GetProperty("id").GetRawText()},\"return\":{result}}}");
    }
}

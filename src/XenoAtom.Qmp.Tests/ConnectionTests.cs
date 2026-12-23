// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace XenoAtom.Qmp.Tests;

/// <summary>What happens to the calls when one of them, the connection or the client ends at a bad moment.</summary>
[TestClass]
public sealed class ConnectionTests
{
    [TestMethod]
    public async Task Call_that_is_cancelled_while_it_is_written_does_not_disturb_the_others()
    {
        using var stream = new FakeQemuStream();
        await using var client = await QmpClient.ConnectAsync(stream);
        var first = client.ExecuteAsync("first");
        var firstId = await stream.ReadCommandAsync("first");

        var isWriting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        stream.Writing = token =>
        {
            isWriting.TrySetResult();
            return goOn.Task.WaitAsync(token);
        };
        using var stop = new CancellationTokenSource();
        var second = client.ExecuteAsync("second", cancellationToken: stop.Token);
        await isWriting.Task.WaitAsync(TestTime.Limit);
        await stop.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => second.WaitAsync(TestTime.Limit));

        stream.Answer(firstId, "1");
        Assert.AreEqual(1, (await first.WaitAsync(TestTime.Limit)).GetInt32());
        Assert.IsTrue(client.IsConnected);

        // The message goes on until its end, and then the next one follows. The answer that nobody waits for is ignored.
        goOn.SetResult();
        stream.Answer(await stream.ReadCommandAsync("second"), "2");
        var third = client.ExecuteAsync("third");
        stream.Answer(await stream.ReadCommandAsync("third"), "3");
        Assert.AreEqual(3, (await third.WaitAsync(TestTime.Limit)).GetInt32());
    }

    [TestMethod]
    public async Task Answer_that_came_before_the_connection_broke_reaches_its_call()
    {
        using var stream = new FakeQemuStream();
        await using var client = await QmpClient.ConnectAsync(stream);
        var first = client.ExecuteAsync("first");
        var firstId = await stream.ReadCommandAsync("first");

        stream.Writing = _ => throw new IOException("broken pipe");
        var second = client.ExecuteAsync("second");
        await WaitUntilAsync(() => !client.IsConnected);
        stream.Answer(firstId, "1");
        stream.EndReading();
        Assert.AreEqual(1, (await first.WaitAsync(TestTime.Limit)).GetInt32());
        await Assert.ThrowsExactlyAsync<QmpConnectionException>(() => second.WaitAsync(TestTime.Limit));
    }

    [TestMethod]
    public async Task Connection_is_closed_when_it_breaks_and_not_only_when_the_client_is_disposed()
    {
        var stream = new FakeQemuStream();
        await using var client = await QmpClient.ConnectAsync(stream);
        stream.Send("this is not JSON");
        await stream.Disposed.WaitAsync(TestTime.Limit);
        Assert.IsFalse(client.IsConnected);
    }

    [TestMethod]
    public async Task Each_disposal_ends_after_the_connection_is_closed()
    {
        var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = new FakeQemuStream { Disposing = () => goOn.Task };
        var client = await QmpClient.ConnectAsync(stream);
        var first = client.DisposeAsync().AsTask();
        await stream.Disposed.WaitAsync(TestTime.Limit);
        var second = client.DisposeAsync().AsTask();
        Assert.IsFalse(second.IsCompleted);
        goOn.SetResult();
        await Task.WhenAll(first, second).WaitAsync(TestTime.Limit);
    }

    [TestMethod]
    public async Task Quit_accepts_that_QEMU_ends_without_an_answer()
    {
        foreach (var error in new Exception?[] { null, new IOException("connection reset") })
        {
            using var stream = new FakeQemuStream();
            await using var client = await QmpClient.ConnectAsync(stream);
            var quit = client.QuitAsync();
            await stream.ReadCommandAsync("quit");
            stream.EndReading(error);
            await quit.WaitAsync(TestTime.Limit);
            Assert.IsFalse(client.IsConnected);
        }
    }

    [TestMethod]
    public async Task Time_limit_includes_the_connection_itself()
    {
        // Nobody accepts, and there is no place left, so the next one gets no answer.
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var waiting = new List<Socket>();
        try
        {
            while (true)
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                waiting.Add(socket);
                using var time = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                try
                {
                    await socket.ConnectAsync(listener.LocalEndPoint!, time.Token);
                }
                catch (Exception exception) when (exception is OperationCanceledException or SocketException)
                {
                    break;
                }
            }
            // The limit of the test is outside, because its exception is the same.
            await Assert.ThrowsExactlyAsync<TimeoutException>(() => QmpClient.ConnectAsync(listener.LocalEndPoint!, new QmpClientOptions { ConnectTimeout = TimeSpan.FromMilliseconds(100) })).WaitAsync(TestTime.Limit);
        }
        finally
        {
            foreach (var socket in waiting) socket.Dispose();
        }
    }

    [TestMethod]
    public async Task Answer_can_be_as_deep_as_QEMU_allows()
    {
        using var stream = new FakeQemuStream();
        await using var client = await QmpClient.ConnectAsync(stream);
        var call = client.ExecuteAsync("query-block");
        stream.Answer(await stream.ReadCommandAsync("query-block"), new string('[', 1000) + new string(']', 1000));
        Assert.AreEqual(JsonValueKind.Array, (await call.WaitAsync(TestTime.Limit)).ValueKind);
    }

    [TestMethod]
    [DataRow("[]")]
    [DataRow("{}")]
    [DataRow("""{"running": "yes", "status": "running"}""")]
    [DataRow("""{"running": true, "status": null}""")]
    public async Task Status_that_nobody_can_read_ends_the_connection(string status)
    {
        using var stream = new FakeQemuStream();
        await using var client = await QmpClient.ConnectAsync(stream);
        var call = client.QueryStatusAsync();
        stream.Answer(await stream.ReadCommandAsync("query-status"), status);
        await Assert.ThrowsExactlyAsync<QmpProtocolException>(() => call.WaitAsync(TestTime.Limit));
        Assert.IsFalse(client.IsConnected);
    }

    [TestMethod]
    [DataRow("a\uFFFFb")]
    [DataRow("a\uFDD0b")]
    [DataRow("a\U0001FFFEb")]
    public async Task Text_that_QEMU_cannot_read_is_refused_and_does_not_end_the_connection(string text)
    {
        using var stream = new FakeQemuStream();
        await using var client = await QmpClient.ConnectAsync(stream);
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await client.ScreendumpAsync(text).WaitAsync(TestTime.Limit));
        Assert.IsFalse(stream.HasCommand);
        Assert.IsTrue(client.IsConnected);
    }

    [TestMethod]
    [DataRow("\"a\uFFFFb\"")]
    [DataRow("\"a\U0001FFFEb\"")]
    [DataRow("""
        "a\uFFFFb"
        """)]
    [DataRow("""
        "a\ud800b"
        """)]
    [DataRow("""
        "a\udc00b"
        """)]
    [DataRow("""
        "a\ud83d\u0061"
        """)]
    public async Task Text_that_a_converter_writes_by_itself_is_checked_too(string json)
    {
        using var stream = new FakeQemuStream();
        await using var client = await QmpClient.ConnectAsync(stream);
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => client.ExecuteAsync("echo", new JsonObject { ["text"] = JsonValue.Create(new RawText(json)) })).WaitAsync(TestTime.Limit);
        Assert.IsFalse(stream.HasCommand);
        Assert.IsTrue(client.IsConnected);

        foreach (var good in (string[])["\"\u00E9 \U0001F600\"", """
            "\ud83d\ude00 \u0000 \\ud800"
            """])
        {
            var call = client.ExecuteAsync("echo", new JsonObject { ["text"] = JsonValue.Create(new RawText(good)) });
            stream.Answer(await stream.ReadCommandAsync("echo"));
            await call.WaitAsync(TestTime.Limit);
        }
    }

    [TestMethod]
    [DataRow("\u00FF")]
    [DataRow("""
        \ud800
        """)]
    public async Task Answer_with_a_text_that_nobody_can_read_ends_the_connection(string text)
    {
        using var stream = new FakeQemuStream();
        await using var client = await QmpClient.ConnectAsync(stream);
        var call = client.ExecuteAsync("query-name");
        // In Latin-1, the first text is a byte that UTF-8 does not have.
        stream.Send(Encoding.Latin1.GetBytes($$"""{"return": {"name": "{{text}}"}, "id": "{{await stream.ReadCommandAsync("query-name")}}"}""" + "\n"));
        await Assert.ThrowsExactlyAsync<QmpProtocolException>(() => call).WaitAsync(TestTime.Limit);
        Assert.IsFalse(client.IsConnected);
        await stream.Disposed.WaitAsync(TestTime.Limit);
    }

    [TestMethod]
    [DataRow("null")]
    [DataRow("0")]
    [DataRow("{}")]
    [DataRow("""{"class": "GenericError"}""")]
    [DataRow("""{"class": 1, "desc": "It is wrong"}""")]
    public async Task Error_that_nobody_can_read_ends_the_connection(string error)
    {
        using var stream = new FakeQemuStream();
        await using var client = await QmpClient.ConnectAsync(stream);
        var call = client.ExecuteAsync("query-name");
        stream.Send($$"""{"error": {{error}}, "id": "{{await stream.ReadCommandAsync("query-name")}}"}""");
        await Assert.ThrowsExactlyAsync<QmpProtocolException>(() => call).WaitAsync(TestTime.Limit);
        Assert.IsFalse(client.IsConnected);
    }

    [TestMethod]
    [DataRow("{}")]
    [DataRow("""[{"name": 1}]""")]
    public async Task Commands_that_nobody_can_read_end_the_connection(string commands)
    {
        using var stream = new FakeQemuStream();
        await using var client = await QmpClient.ConnectAsync(stream);
        var call = client.QueryCommandsAsync();
        stream.Answer(await stream.ReadCommandAsync("query-commands"), commands);
        await Assert.ThrowsExactlyAsync<QmpProtocolException>(() => call).WaitAsync(TestTime.Limit);
        Assert.IsFalse(client.IsConnected);
    }

    [TestMethod]
    public async Task Newest_event_always_has_a_place()
    {
        // There is place for one of these events. So each one that comes drops the one before it, except when the reader has that one already.
        const int count = 300_000;
        var queue = new EventQueue(maxCount: 10, maxLength: 100);
        var reading = Task.Run(async () =>
        {
            var isRead = new bool[count];
            await foreach (var item in queue.ReadAsync(CancellationToken.None)) isRead[int.Parse(item.Name, CultureInfo.InvariantCulture)] = true;
            return isRead;
        });

        var hasDropped = new bool[count];
        for (var i = 0; i < count; i++)
        {
            var before = queue.DroppedCount;
            queue.Add(new QmpEvent(i.ToString(CultureInfo.InvariantCulture), null, null), 60);
            hasDropped[i] = queue.DroppedCount != before;
        }
        queue.Complete(null);

        var all = await reading.WaitAsync(TestTime.Limit);
        Assert.IsTrue(all[^1]);
        for (var i = 1; i < count; i++) Assert.AreNotEqual(hasDropped[i], all[i - 1], $"The event {i} came, and the one before it was {(all[i - 1] ? "read, but another one was dropped" : "neither read nor dropped")}.");
    }

    [TestMethod]
    public async Task Events_that_nobody_reads_do_not_fill_the_memory()
    {
        const int limit = 1024 * 1024;
        using var stream = new FakeQemuStream();
        await using var client = await QmpClient.ConnectAsync(stream, new QmpClientOptions { MaxMessageBytes = limit });
        var data = new string('x', limit / 10);
        for (var i = 0; i < 100; i++) stream.Send($$"""{"event": "E{{i}}", "data": "{{data}}"}""");
        stream.EndReading();
        await WaitUntilAsync(() => !client.IsConnected);

        var length = 0L;
        QmpEvent? last = null;
        await foreach (var item in client.ReadEventsAsync())
        {
            length += item.Data!.Value.GetString()!.Length;
            last = item;
        }
        Assert.AreEqual("E99", last?.Name);
        Assert.IsLessThanOrEqualTo(limit, length);
        Assert.IsGreaterThan(limit / 2, length);
        Assert.AreEqual(100 - length / data.Length, client.DroppedEventCount);
    }

    [TestMethod]
    public async Task Time_that_QEMU_does_not_know_is_no_time()
    {
        using var stream = new FakeQemuStream();
        await using var client = await QmpClient.ConnectAsync(stream);
        stream.Send("""{"event": "A", "timestamp": {"seconds": -1, "microseconds": -1}}""");
        stream.Send("""{"event": "B", "timestamp": {"seconds": "now", "microseconds": 1}}""");
        stream.Send("""{"event": "C", "timestamp": {"seconds": 9000000000000000000, "microseconds": 1}}""");
        stream.EndReading();
        var names = new List<string>();
        await foreach (var item in client.ReadEventsAsync())
        {
            names.Add(item.Name);
            Assert.IsNull(item.Timestamp);
        }
        CollectionAssert.AreEqual(new[] { "A", "B", "C" }, names);
    }

    [TestMethod]
    public async Task End_that_comes_from_broken_data_is_no_normal_end_for_the_events()
    {
        using var stream = new FakeQemuStream();
        await using var client = await QmpClient.ConnectAsync(stream);
        stream.Send("""{"event": "RESET"}""");
        stream.Send("this is not JSON");
        var names = new List<string>();
        await Assert.ThrowsExactlyAsync<QmpProtocolException>(async () =>
        {
            await foreach (var item in client.ReadEventsAsync()) names.Add(item.Name);
        });
        Assert.AreEqual("RESET", names.Single());
    }

    [TestMethod]
    public async Task Second_reader_of_the_events_is_refused()
    {
        using var stream = new FakeQemuStream();
        await using var client = await QmpClient.ConnectAsync(stream);
        await using var first = client.ReadEventsAsync().GetAsyncEnumerator();
        var next = first.MoveNextAsync();
        await using var second = client.ReadEventsAsync().GetAsyncEnumerator();
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await second.MoveNextAsync().AsTask().WaitAsync(TestTime.Limit));
        stream.Send("""{"event": "RESET"}""");
        Assert.IsTrue(await next);
    }

    [TestMethod]
    public async Task Error_without_a_number_tells_what_QEMU_says()
    {
        using var stream = new FakeQemuStream();
        await using var client = await QmpClient.ConnectAsync(stream);
        var call = client.ExecuteAsync("ping");
        await stream.ReadCommandAsync("ping");
        stream.Send("""{"error": {"class": "GenericError", "desc": "JSON parse error, stray"}}""");
        var error = await Assert.ThrowsExactlyAsync<QmpProtocolException>(() => call.WaitAsync(TestTime.Limit));
        Assert.Contains("JSON parse error, stray", error.Message);
    }

    [TestMethod]
    public async Task Connection_that_cannot_begin_has_one_kind_of_exception()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var connecting = QmpClient.ConnectTcpAsync("127.0.0.1", port);
        using (var socket = await listener.AcceptSocketAsync()) socket.LingerState = new LingerOption(true, 0); // Resets the connection
        await Assert.ThrowsExactlyAsync<QmpConnectionException>(() => connecting.WaitAsync(TestTime.Limit));
        listener.Stop();
        await Assert.ThrowsExactlyAsync<QmpConnectionException>(() => QmpClient.ConnectTcpAsync("127.0.0.1", port).WaitAsync(TestTime.Limit));
    }

    /// <summary>Waits for an effect that nobody tells. The pause only gives the processor away.</summary>
    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var time = new CancellationTokenSource(TestTime.Limit);
        while (!condition()) await Task.Delay(1, time.Token);
    }

    /// <summary>JSON that a converter writes as it is.</summary>
    [JsonConverter(typeof(RawTextConverter))]
    private sealed record RawText(string Json);

    private sealed class RawTextConverter : JsonConverter<RawText>
    {
        public override RawText Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new NotSupportedException();
        public override void Write(Utf8JsonWriter writer, RawText value, JsonSerializerOptions options) => writer.WriteRawValue(value.Json);
    }
}

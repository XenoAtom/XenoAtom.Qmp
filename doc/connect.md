# Connect

QEMU needs a monitor that speaks QMP. The option `-qmp` adds one, and QEMU either listens or connects:

| QEMU | Client |
| :--- | :--- |
| `-qmp tcp:127.0.0.1:4444,server=on,wait=off` | `QmpClient.ConnectTcpAsync("127.0.0.1", 4444)` |
| `-qmp unix:/run/user/1000/vm.sock,server=on,wait=off` | `QmpClient.ConnectUnixAsync("/run/user/1000/vm.sock")` |
| `-qmp pipe:my-vm`, on Windows | [A named pipe](#a-named-pipe-of-windows) |
| `-qmp tcp:127.0.0.1:4444` | [QEMU connects to your program](#a-program-that-starts-qemu) |

`wait=off` lets the virtual machine start without a client. With `wait=on`, QEMU does nothing until one is there. Use `-qmp` and not `-qmp-pretty`: the client reads one message per line, and the other one spreads them over several lines.

The client is ready when the call returns. `client.Greeting` has the version of QEMU.

## One client at a time

QEMU serves one client on each monitor. Another one can connect, but gets no greeting until the first one has gone: it ends with a `TimeoutException` after `ConnectTimeout`. Dispose a client that you no longer need, or give QEMU a second `-qmp` for the other program.

## A program that starts QEMU

A QEMU that has just started needs a moment until it listens, and the port must be free. Neither is a problem when QEMU connects to your program:

```csharp
using var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
var port = ((IPEndPoint)listener.LocalEndpoint).Port;

using var qemu = Process.Start("qemu-system-x86_64", ["-S", "-qmp", $"tcp:127.0.0.1:{port}"]);
var socket = await listener.AcceptSocketAsync();
await using var client = await QmpClient.ConnectAsync(new NetworkStream(socket, ownsSocket: true));

await client.ContAsync();
```

With `-S` the machine waits for `ContAsync`, so that the client sees everything from the beginning. The [sample](../samples/HelloQmp/Program.cs) does it like this, and also ends when QEMU cannot start.

When QEMU has to listen, try again while there is a `QmpConnectionException` and its process still runs.

## A named pipe of Windows

`PipeOptions.Asynchronous` is necessary: without it, the client cannot read and write at the same time.

```csharp
var pipe = new NamedPipeClientStream(".", "my-vm", PipeDirection.InOut, PipeOptions.Asynchronous);
await pipe.ConnectAsync();
await using var client = await QmpClient.ConnectAsync(pipe);
```

Any other `Stream` works in the same way, when it can read and write at the same time, and when a cancellation stops both. Otherwise `ConnectAsync` can wait longer than its time limit, and so can `DisposeAsync` with `leaveOpen: true`. The client closes the stream, except with `leaveOpen: true`.

## Options

| `QmpClientOptions` | Default | |
| :--- | :--- | :--- |
| `ConnectTimeout` | 15 seconds | From the first packet until QEMU is ready for commands |
| `DefaultCommandTimeout` | 30 seconds | [For the answer to a command](commands.md#time-limits) |
| `MaxMessageBytes` | 4 MiB | For one message of QEMU. A longer one ends the connection. The answer to `query-qmp-schema`, which is a long one, has less than 300 KB. |
| `EventQueueCapacity` | 256 | [For events that wait](events.md#events-that-nobody-reads) |

## The end

`DisposeAsync` ends the connection, and the virtual machine goes on. `QuitAsync` ends QEMU.

When QEMU ends or the connection breaks, `IsConnected` becomes `false`, all calls that wait end with a `QmpConnectionException`, and the loop over the events ends. The client does not connect again by itself: create a new one.

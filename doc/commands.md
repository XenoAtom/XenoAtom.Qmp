# Run commands

`ExecuteAsync` runs any command. Its arguments are a `JsonObject`, and its result is a `JsonElement`:

```csharp
await client.ExecuteAsync("set_link", new JsonObject { ["name"] = "net0", ["up"] = false });

var disks = await client.ExecuteAsync("query-block");
foreach (var disk in disks.EnumerateArray())
{
    Console.WriteLine(disk.GetProperty("device").GetString());
}
```

The [reference of QEMU](https://www.qemu.org/docs/master/interop/qemu-qmp-ref.html) describes all commands. `QueryCommandsAsync` gives the names of those that your QEMU has, and `QueryQmpSchemaAsync` also their arguments and results.

There are methods for the common ones. They have the name of the command:

| Method | |
| :--- | :--- |
| `QueryStatusAsync` | Whether the machine runs, and why not |
| `StopAsync`, `ContAsync` | Pause it, and let it go on |
| `SystemPowerdownAsync` | Press the power button. The guest decides what it does. |
| `SystemResetAsync` | Press the reset button |
| `QuitAsync` | End QEMU at once. For the guest, this is like pulling the plug. |
| `ScreendumpAsync`, `SendInputEventsAsync` | [Screen, keyboard and mouse](screen.md) |

A few things exist only in the monitor for people. `human-monitor-command` runs its commands, and the result is a text:

```csharp
var text = (await client.ExecuteAsync("human-monitor-command", new JsonObject { ["command-line"] = "info registers" })).GetString();
```

## Done, or only accepted

An answer says that QEMU has accepted the command. For some commands the work comes later, and an [event](events.md) tells about it: `RESET` after `system_reset`, `SHUTDOWN` after `system_powerdown`, or `JOB_STATUS_CHANGE` for a job.

## Time limits

A call waits 30 seconds for its answer, or for `DefaultCommandTimeout` of the options. Then it ends with a `TimeoutException`. One command can have a limit of its own:

```csharp
await client.ExecuteAsync("human-monitor-command", new JsonObject { ["command-line"] = "savevm before" }, TimeSpan.FromMinutes(5));
```

A call that you cancel, or that takes too long, ends at once. The command itself does not: one that was sent already is still run, and nobody gets its result. The other calls and the connection go on.

Several threads can use a client at the same time. QEMU runs the commands one after the other, in the order in which they arrive. So a command that takes long also holds up the next ones.

## Errors

| Exception | When | Connection |
| :--- | :--- | :--- |
| `QmpCommandException` | QEMU refuses the command, or it has failed. `ErrorDescription` says why. | goes on |
| `TimeoutException` | There was no answer in time. | goes on |
| `OperationCanceledException` | Your token was cancelled. | goes on |
| `ArgumentException` | An argument is wrong. Nothing was sent. | goes on |
| `QmpConnectionException` | Nobody listens, QEMU has ended, or the connection is broken. | has ended |
| `QmpProtocolException` | The other side has sent something that is not QMP, or a message that is too long. | has ended |
| `ObjectDisposedException` | The client was disposed. | has ended |

The three of this library are a `QmpException`.

After a `TimeoutException` or a `QmpConnectionException`, nobody knows whether QEMU has run the command. Ask for the state before you send it again.

`ErrorClass` is `CommandNotFound` when this QEMU does not have the command, and `GenericError` for nearly everything else. `ErrorDescription` is for people, and changes from version to version.

> [!NOTE]
> QEMU cannot read the noncharacters of Unicode, such as U+FFFF, and does not say which command had one. So the client refuses such a text with an `ArgumentException`, and the connection goes on.

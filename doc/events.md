# Follow events

QEMU tells what happens to the virtual machine. `ReadEventsAsync` gives it in its order, beginning with the first event after the connection:

```csharp
await foreach (var item in client.ReadEventsAsync(cancellationToken))
{
    switch (item.Name)
    {
        case "RESET":
            Console.WriteLine($"{item.Timestamp:u} The machine restarts");
            break;
        case "SHUTDOWN":
            Console.WriteLine($"{item.Timestamp:u} It ends: {item.Data?.GetProperty("reason")}");
            break;
    }
}
```

`Data` has what QEMU says about the event, or is `null`. `Timestamp` is in UTC, from the clock of the computer on which QEMU runs. The [reference of QEMU](https://www.qemu.org/docs/master/interop/qemu-qmp-ref.html) describes all events. Some common ones are:

| Event | |
| :--- | :--- |
| `STOP`, `RESUME` | The machine is paused, or goes on |
| `RESET` | It restarts. `guest` in `Data` says whether the guest has asked for it. After `system_reset` there can be two: the firmware of a PC often restarts once more by itself. |
| `POWERDOWN` | Somebody has pressed its power button |
| `SHUTDOWN` | It is switched off, or QEMU ends |

## One reader

A client has one reader at a time. A second one gets an `InvalidOperationException`, because each of them would miss the events that the other one gets. When a reader stops, the events that follow wait for the next one. So this waits for one event, and loses none after it:

```csharp
await client.SystemResetAsync();
await foreach (var item in client.ReadEventsAsync(cancellationToken))
{
    if (item.Name == "RESET") break;
}
```

Commands can run inside of the loop.

## Events that nobody reads

They wait in a queue. When there are more than `EventQueueCapacity` (256), or when they are longer than `MaxMessageBytes` together (4 MiB), the oldest ones are dropped. `DroppedEventCount` counts them. A program that does not need events can ignore them.

QEMU itself also has a limit: some events, such as `RTC_CHANGE`, come at most once per second, and only the last one counts.

## The end

The loop ends without an exception when QEMU ends, when the connection breaks, or when the client is disposed. It ends with a `QmpProtocolException` when the connection has ended because of something that is not QMP. The events before the end always come first.

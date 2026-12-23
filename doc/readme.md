# XenoAtom.Qmp documentation

QEMU has a monitor: a connection on which another program can control the virtual machine while it runs. QMP is the language of this connection. The client sends a command, QEMU answers it, and in between QEMU tells what happens to the machine.

| Word | Meaning |
| :--- | :--- |
| Client | A `QmpClient`. It is one connection to one QEMU. |
| Command | What the client asks for, such as `query-status` or `system_reset`. All of them are in the [reference of QEMU](https://www.qemu.org/docs/master/interop/qemu-qmp-ref.html). |
| Event | What QEMU tells without being asked, such as `RESET` or `SHUTDOWN` |
| Guest | The system that runs in the virtual machine |

## Pages

Start with the [quick start](../readme.md#-quick-start).

1. [Connect](connect.md): the options for QEMU, and how a program starts one itself.
2. [Run commands](commands.md): arguments, results, time limits and errors.
3. [Follow events](events.md): what the queue does when nobody reads.
4. [Screen, keyboard and mouse](screen.md): pictures, keys and the pointer.
5. [Security](security.md): what QMP lets others do.

The [sample](../samples/HelloQmp/Program.cs) starts a virtual machine, takes a picture of its screen, restarts it, and ends it.

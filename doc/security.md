# Security

**QMP has no password.** Whoever can connect controls the virtual machine. It is more than this: a command can open, read and write files of the computer on which QEMU runs, with the rights of QEMU, and `migrate` can start programs there. So access to QMP is access to the account that runs QEMU.

- **Never listen for others in the network.** `127.0.0.1` in the options is important: without an address, QEMU listens on all of them.
- **On a computer with several users, prefer a Unix domain socket** in a folder that only you can open. Every user of the computer can connect to a TCP port of `127.0.0.1`.
- **For another computer, use a tunnel** that checks who connects, such as the one of SSH: `ssh -L 4444:/run/user/1000/vm.sock host`.

**What the guest can do.** It chooses what its screen shows, and causes events such as `RESET` as often as it likes. It cannot use the monitor.

## What the other side cannot do

The library does not trust what it receives:

- **Fill the memory.** A message with more than `MaxMessageBytes` ends the connection, and events that nobody reads have a limit too.
- **Stop the program.** Something that is not QMP ends the connection with a `QmpProtocolException`, and a QEMU that does not answer ends the call with a `TimeoutException`.

What QEMU says in an error or in an event can have a text from the guest or from a file. Do not take it for a path, and clean it before you write it to a terminal.

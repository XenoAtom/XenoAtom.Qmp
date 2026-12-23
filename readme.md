# XenoAtom.Qmp [![ci](https://github.com/XenoAtom/XenoAtom.Qmp/actions/workflows/ci.yml/badge.svg)](https://github.com/XenoAtom/XenoAtom.Qmp/actions/workflows/ci.yml) [![NuGet](https://img.shields.io/nuget/v/XenoAtom.Qmp.svg)](https://www.nuget.org/packages/XenoAtom.Qmp/)

<img align="right" width="160px" height="160px" src="https://raw.githubusercontent.com/XenoAtom/XenoAtom.Qmp/main/img/XenoAtom.Qmp.png">

XenoAtom.Qmp controls a virtual machine of [QEMU](https://www.qemu.org) from .NET: pause it, look at its screen, press its keys, and hear when it restarts.

It speaks QMP, the [machine protocol of QEMU](https://www.qemu.org/docs/master/interop/qmp-intro.html), and runs all of its commands.

## ✨ Features

- **Runs every command** of your QEMU, with JSON for the arguments and the result, and with methods for the common ones
- **Follows events,** such as a guest that restarts or switches itself off
- **Sees and acts:** takes pictures of the screen, types text, and moves the pointer to a pixel
- **Connects in every way:** TCP, a Unix domain socket, a named pipe, or a QEMU that connects to your program
- **Calls do not disturb each other:** many can wait at the same time, and one that is cancelled or fails leaves the others alone
- **Has limits:** for the time of each call, and for the memory that messages and unread events can take
- **Tested with a real QEMU,** on Windows and Linux
- **Ready for NativeAOT,** without reflection and without dependencies

## 📐 Requirements

XenoAtom.Qmp targets `net11.0`. It is tested on Windows and Linux with QEMU 10.2 and 11.2. Most of it does not depend on the version of QEMU: pictures as PNG need 7.1.

```sh
dotnet add package XenoAtom.Qmp
```

## 🚀 Quick start

Start a virtual machine that listens for one client on your computer:

```sh
qemu-system-x86_64 -qmp tcp:127.0.0.1:4444,server=on,wait=off
```

Then control it:

```csharp
using System.Text.Json.Nodes;
using XenoAtom.Qmp;

await using var client = await QmpClient.ConnectTcpAsync("127.0.0.1", 4444);
Console.WriteLine($"QEMU {client.Greeting.Version} is {(await client.QueryStatusAsync()).Status}");

// Look at the screen, and press keys
await client.ScreendumpAsync(Path.GetFullPath("screen.png"), QmpImageFormat.Png);
await client.SendInputEventsAsync(QmpKeyMapper.CreateKeyCombo("ctrl", "alt", "delete"));

// Run any other command
var type = await client.ExecuteAsync("qom-get", new JsonObject { ["path"] = "/machine", ["property"] = "type" });
Console.WriteLine($"It is a {type}"); // pc-i440fx-11.2-machine

// Follow what happens, until QEMU ends
await foreach (var item in client.ReadEventsAsync())
{
    Console.WriteLine($"{item.Name} {item.Data}"); // RESET {"guest": true, "reason": "guest-reset"}
}
```

> [!WARNING]
> **QMP has no password.** Whoever can connect controls the virtual machine, and can read and write files of the computer on which QEMU runs. Never let it listen on an address that others can reach. See [Security](doc/security.md).

## 📖 Documentation

- [Connect](doc/connect.md)
- [Run commands](doc/commands.md)
- [Follow events](doc/events.md)
- [Screen, keyboard and mouse](doc/screen.md)
- [Security](doc/security.md)
- [A small sample](samples/HelloQmp/Program.cs) that starts a virtual machine, takes a picture of its screen, and restarts it

## 🏗️ Build

```sh
cd src
dotnet test -c Release
```

## 🪪 License

This software is released under the [BSD-2-Clause license](https://opensource.org/licenses/BSD-2-Clause).

## 🤗 Author

Alexandre Mutel aka [xoofx](https://xoofx.github.io).

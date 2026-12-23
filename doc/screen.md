# Screen, keyboard and mouse

## Take a picture

```csharp
await client.ScreendumpAsync("/tmp/screen.png", QmpImageFormat.Png);
```

QEMU writes the file, so the path belongs to the computer on which it runs. Use a complete one: others begin at the working directory of QEMU. A file that exists is replaced. The file is complete when the call returns.

PNG needs QEMU 7.1 that was built with it, and others refuse it with a `QmpCommandException`. Every QEMU can write PPM, and `PpmToPngConverter` makes a PNG from it:

```csharp
await client.ScreendumpAsync("/tmp/screen.ppm");
var png = PpmToPngConverter.Convert(await File.ReadAllBytesAsync("/tmp/screen.ppm"));
```

It works without a window, with `-display none`. The machine needs a graphics card, which it has by default.

## Press keys

```csharp
await client.SendInputEventsAsync(QmpKeyMapper.CreateKeyCombo("ctrl", "alt", "delete"));
await client.SendInputEventsAsync(QmpKeyMapper.FromAsciiText("root\n"));
```

The names are those of [`QKeyCode`](https://www.qemu.org/docs/master/interop/qemu-qmp-ref.html) in QEMU, such as `a`, `f1`, `ret` and `meta_l`. `CreateKeyCombo` also knows other common names, such as `enter`, `escape` and `win`. `QmpKeyEvent` presses or releases one key, for one that stays pressed.

`FromAsciiText` knows the letters, digits and signs of a US keyboard. The guest gets keys and not characters: with another keyboard layout, it sees other characters.

> [!IMPORTANT]
> A PS/2 or USB keyboard keeps about 16 events until the guest has read them, and QEMU drops the others without an error. A key has two events, and one with shift has four. Send a longer text in parts, with a short pause after each one:
>
> ```csharp
> foreach (var character in "cat /proc/cpuinfo\n")
> {
>     await client.SendInputEventsAsync(QmpKeyMapper.FromAsciiText([character]));
>     await Task.Delay(20);
> }
> ```

## Move the pointer

The guest needs a tablet, for example `-usb -device usb-tablet` or `-device virtio-tablet-pci`. The position is a pixel of the screen, so take its size from a picture:

```csharp
var file = Path.GetFullPath("screen.png");
await client.ScreendumpAsync(file, QmpImageFormat.Png);
PpmToPngConverter.TryReadPngDimensions(await File.ReadAllBytesAsync(file), out var width, out var height);

var (x, y) = QmpAbsEvent.FromPixelCoordinates(200, 150, width, height);
await client.SendInputEventsAsync([x, y]);
await client.SendInputEventsAsync([new QmpButtonEvent(QmpInputButton.Left, down: true)]);
await client.SendInputEventsAsync([new QmpButtonEvent(QmpInputButton.Left, down: false)]);
```

With a normal mouse, `QmpRelEvent` moves the pointer from where it is. How far it goes depends on the guest.

The wheel is a button: press and release `WheelUp` or `WheelDown` for each step.

A paused machine takes no input: the call ends with a `QmpCommandException`.

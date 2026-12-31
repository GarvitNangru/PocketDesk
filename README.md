<img src="src/web/icon-192.png" width="96" alt="">

# PocketDesk

See and control your Windows PC from a phone or tablet, over your own Wi-Fi. Nothing to install on the device: it runs in
the browser.

While a device is connected, the PC gets a screen of exactly that device's shape, with text and buttons large enough to
read on it. The PC's own monitors turn off for that time, or stay on and show the same picture.

## Set it up

You need Windows 11, an NVIDIA graphics card, and:

```
winget install Microsoft.DotNet.SDK.10 Gyan.FFmpeg
```

1. Download this repository and, in its folder, run
   `dotnet publish src -c Release -o App -p:PublishSingleFile=true --self-contained false`
2. Start `App\PocketDesk.exe`. It sits in the system tray. If Windows asks about the firewall, click **Allow**.
3. Right-click the tray icon and choose **Fit the screen to the device**. This installs the screen driver, so Windows asks
   for permission. Without it, devices show your monitor, enlarged.

## Use it

1. On the device, on the same Wi-Fi, open the address from the tray menu (**Copy address for the device**).
2. Tap **Open PocketDesk** and continue past the browser's warning.
3. The first time, the PC asks whether to allow the device. Click **Yes** only if both show the same code.
4. Tap the picture once to go full screen.

To stop, tap **Disconnect** on the toolbar; the PC's monitors come back at once. Closing the page or locking the device
works too, about 10 seconds later.

| Input | Does |
| --- | --- |
| Fingers | A real Windows touchscreen: tap, swipe, pinch, press and hold for right click |
| Two fingers dragged | Mouse wheel, for programs that do not scroll by touch, such as terminals |
| Scroll | Turns the mouse wheel with one finger; tap and press-and-hold still work |
| S Pen, Apple Pencil | A real Windows Ink pen with pressure and tilt |
| Keys | On-screen keyboard. Opens by itself when a text field is selected on the PC |
| Write (tab on the keyboard) | Handwriting, turned into text by the device |
| Game | Held keys, mouse buttons and a joystick that moves the mouse |
| Ctrl / Shift / Alt | Tap to lock, hold for a moment |
| Gear | PC monitor on or off, drawing buttons, quality, frame rate, pen pressure, keyboard size, toolbar side |

A device with an unusual screen size makes Windows ask for administrator permission once, to add that size.

## Tray menu

- **Keep the monitor on**: the device shows the same picture as the monitor, enlarged while it is connected.
- **Forget allowed devices**: every device has to ask again.
- **Remove the screen driver**: uninstalls the driver and PocketDesk's firewall rule.

## Security

An allowed device has full control of the PC, so treat it like a key to it.

- Only devices allowed on the PC can connect. Each device has a private key that never leaves its browser and signs in
  with it, so neither a copy of the list in `App\data` nor a recorded connection lets anyone in.
- Only PocketDesk's own page may connect, and only over an encrypted connection. Other websites are refused.
- There is no cloud service. The firewall rule added with the screen driver only lets in devices on the same network. Do not
  forward its ports to the internet.
- The certificate is made on this PC, its key is encrypted for this Windows account, and it cannot vouch for other sites.
- The browser warning means the device cannot check that it is really talking to this PC, so only continue past it on a
  network you trust.
- Never share the `App\data` folder. It holds this PC's key and the list of allowed devices.

## Limits

- Windows' lock screen and permission prompts cannot be shown or answered from the device. Windows only lets the PC's own
  keyboard and mouse do that.
- No sound.
- Used with a Galaxy S25 Ultra in Chrome. iPads were the original target but have not been tested with this version.

## Contributing

Improvements are welcome: bug reports, ideas and pull requests. [CONTRIBUTING.md](CONTRIBUTING.md) explains how to start and
what would help most.

## Credits

PocketDesk grew out of a friend's iPad drawing display app; most of the streaming, pen and keyboard code comes from it.
The screen is [Virtual Display Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver) 26.12.3 (MIT), included
unchanged in `src\driver`.

[MIT license](LICENSE)

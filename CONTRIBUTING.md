# Contributing

Everyone is welcome to improve PocketDesk, whether that is a bug report, an idea, a fix or a better sentence in the README.

## Report a bug or suggest something

[Open an issue](https://github.com/GarvitNangru/PocketDesk/issues). For a bug, say what you did, what happened, which device
and browser you used, and add the matching lines from `App\data\log.txt`. Remove names and addresses from them first, and
never post the other files in `App\data`.

## Report a security hole

Please do not open a public issue for it. [Report it privately](https://github.com/GarvitNangru/PocketDesk/security/advisories/new)
instead, so it can be fixed before everyone knows about it.

## Change the code

1. Fork the repository and make a branch.
2. Quit PocketDesk from the tray, then build it as described in the [README](README.md#set-it-up).
3. Try your change on a real phone or tablet if you can. `App\PocketDesk.exe --inputtest` checks pen input; add `--touch`,
   `--keys`, `--field` or `--rel` to check the others.
4. Open a pull request that says what changed, why, and what you tested it on.

Small pull requests that do one thing are the easiest to accept. For something big, open an issue first so nobody does
work that does not fit.

| Where | What |
| --- | --- |
| `src\HostServer.cs`, `src\ClientSession.cs` | The server, sign-in and messages from the device |
| `src\Streamer.cs` | Screen capture and video |
| `src\InputInjector.cs` | Touch, pen, mouse and keyboard on the PC |
| `src\DeviceScreen.cs`, `src\Topology.cs`, `src\DisplayDriver.cs` | The device's screen, monitors and the driver |
| `src\TrayApp.cs` | Tray menu and the approval window |
| `src\web` | The page the device opens |
| `src\logo.svg` | The logo; `src\app.ico` and `src\web\icon-*.png` are made from it |

## Keep it safe

PocketDesk hands over control of a whole PC, so these must stay true:

- No device gets in without being approved on the PC, not even from the PC itself.
- Only PocketDesk's own page may connect.
- The driver files stay exactly as their project released them.
- The PC's monitors always come back, even after a crash.

## Help wanted

- Testing on iPads and other Android devices
- AMD and Intel graphics cards; video encoding is NVIDIA only for now
- Sound on the device
- Copy and paste between the device and the PC

By contributing, you agree that your work is published under the [MIT license](LICENSE).

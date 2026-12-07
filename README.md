# Snefnug

A small Windows app that lets snow fall over the whole desktop, in front of every
other window. The snow settles at the bottom of the screen, and a snow plow clears
it when you ask for it.

The app's own menu is in Danish ("snefnug" means snowflake).

## What it does

- **Snow on every screen.** One transparent overlay per monitor, always on top.
  Mouse clicks go straight through it, so it never gets in the way of your work.
- **Snow piles up.** Flakes that reach the bottom settle into a drift that can
  grow to half the height of the screen. The drift is slightly see-through.
- **Snow plow.** Move the mouse into the bottom 50 pixels of a screen and a plow
  drives across it and cuts a tunnel as high as the truck. Snow above the tunnel
  stays hanging until the truck has passed and then falls down. If the drift was
  deeper than the truck, the plow turns around and takes another pass.
- **Pauses by itself** when the session is locked, or when a full-screen app or a
  presentation is in front.

## Tray menu

Right-click the icon in the notification area:

| Item | What it does |
| --- | --- |
| Pause | Stop and hide the snow until you turn it back on |
| Mængde | Amount of snow: Let (light), Normal, Tæt (heavy), Snestorm (blizzard, mostly a demo) |
| Afslut | Quit |

## Build and run

Needs Windows 10 or 11 and the .NET 11 SDK.

```powershell
dotnet build -c Release
```

```powershell
.\bin\Release\net11.0-windows\Snefnug.exe
```

Only one instance runs at a time.

### Command line switches

| Switch | Effect |
| --- | --- |
| `--storm` | Start at the Snestorm level |
| `--demo` | Start with a drift already on the ground, to try the plow at once |
| `--no-auto-pause` | Never pause automatically |

### Start with Windows

Put a shortcut to `Snefnug.exe` in the Startup folder. This opens the folder:

```powershell
explorer shell:startup
```

## How it works

- **Windows:** one borderless WinForms window per monitor, layered, click-through
  and topmost, with per-monitor DPI awareness.
- **Drawing:** done on the graphics card with Direct2D on a DirectComposition swap
  chain, through the [Vortice](https://github.com/amerkoleci/Vortice.Windows)
  packages. Flakes and the drift are each drawn as one sprite batch per frame.
- **Simulation:** runs on the CPU about 33 times a second. The drift is a height
  value per pixel column, smoothed so it never gets steeper than a set slope.
- **Cost:** roughly 7 % of one CPU core and 110 MB of memory with three screens,
  measured on one laptop.

Everything lives in [Program.cs](Program.cs).

## License

[MIT](LICENSE)

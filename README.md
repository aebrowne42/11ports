# 11ports

Shows what runs in the background on this PC, what starts by itself, and lets you stop or change it. Also runs your dev servers. Covers Windows, WSL and Docker.

## Install

Needs 64-bit Windows 10 or 11, on Intel, AMD or ARM. WSL and Docker are optional.

Build it with the [.NET 10 SDK](https://dotnet.microsoft.com/download):

    powershell -ExecutionPolicy Bypass -File build.ps1

Then start `app\11ports.exe`. With `-Standalone` it makes one file for each kind of PC in `dist\` instead, which also run where .NET isn't installed.

## Use

It lives by the clock: left-click the dot to open it, right-click for quick switches and Quit. Closing the window keeps it running.

| page | |
|---|---|
| **Overview** | What may need you: new services and startup entries, forgotten dev programs, ports open to your network, tunnels, things set to start twice. *This is fine* hides one for good. |
| **Dev servers** | Your own servers, started without a window, logged, restarted if they stop. |
| **Running** | Dev tools and everything that listens on a port: which folder, what started it, how long ago, how much memory. Search by name, port or folder. The filter also shows all programs. |
| **Services** | Windows services and the systemd services you installed in WSL. Start, stop, restart, and choose when they start. |
| **Startup** | Registry, startup folders, Store apps and scheduled tasks in one list, with a switch. *Add* sets up something new, at sign-in or at boot. |

The dot is green when a dev server is on, grey when none is, and amber when something new was installed that starts by itself.

## Dev servers

*Add dev server* suggests commands from what is in the folder. They are kept in `projects.json`, which you can also edit by hand (then click *Reload*). `projects.json.example` shows the form; copy it to `projects.json` to start from it.

| field | |
|---|---|
| `name`, `folder`, `command` | what to run and where. A folder like `\\wsl.localhost\Ubuntu\home\me\app` runs the command inside WSL. |
| `env` | environment variables, for example `{ "PORT": "3100" }` |
| `port` | used to tell whether it answers, and to refuse to start when the port is taken |
| `url` | opened by *Open* (default: localhost with the port) |
| `keepRunning` | restart if it stops, up to 5 times in 5 minutes (on unless `false`) |
| `startWithTray` | start with 11ports (off unless `true`) |

The switches in the window are kept in `state.json` and win over `keepRunning` and `startWithTray`. Logs are in `logs\`.

These files stay on your PC: git ignores them. They are in the source folder when you built 11ports there, and otherwise in `%LOCALAPPDATA%\11ports`.

## What it does to be careful

- It never stops anything by itself. You choose, and it says what else would stop.
- Processes are stopped by id *and* start time, so a reused id can't hit the wrong program. Processes Windows depends on can't be stopped here.
- Dev servers get Ctrl+C first and four seconds to finish.
- It doesn't run as administrator. When one action needs that, Windows asks for that action only.
- It never starts WSL or Docker just to look inside. In WSL it looks and stops things as root, which WSL allows its owner.

## Good to know

- "Publisher" is what a program says about itself. It is not a check against malware.
- A few scheduled tasks are only visible to administrators, so they are missing from the list.
- "Open to your network" means the program accepts such connections. Windows Firewall may still block them.
- Store apps can only be switched in Windows Settings, which opens when you click their switch.

## Check that it works

    app\11ports.exe --selftest | more

Starts small test servers on free ports, stops them, and cleans up. The server parts need Node.js and are skipped without it. Add `basics`, `servers`, `stop` or `wsl` for one part. `--data <folder>` runs a separate copy with its own list.

## The old script

`DevServers.ps1` and `Start Dev Servers.vbs` are the first version. They use the same files, and the two refuse to run at the same time.

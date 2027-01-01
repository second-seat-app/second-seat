# second-seat

**A second person at the same Windows 11 PC, with their own monitors, keyboard, mouse, sound and Windows account.
No custom drivers, no patched system files, one graphics card for both.**

[![Two people at one PC: one takes a screenshot, the other keeps playing](media/second-seat.gif)](media/second-seat.mp4)

We wanted to play WoW together at home on one PC. ASTER, the commercial multiseat tool we tried, did work, but it broke the
Snipping Tool, and then its trial ended. So we went looking for how Windows itself could do it. It turned out that nearly
everything needed is already in the box; this repository is the glue, about 2,700 lines, and
**what we found on the way**, which is probably the more useful part.

This is a gift, not a product. It has been in use at our home since December 2026. It is published as is: take the
code, take the ideas, put them into your own project.

## How it works

Windows has had *child sessions* since Windows 8: a second desktop session that lives next to yours and is reached over
a local Remote Desktop connection. That connection is fine for logging in and for input, and too slow for games and
sound. So only the slow parts go around it.

```mermaid
flowchart LR
  subgraph HW1[Second seat]
    KM[Keyboard, mouse]
    MON[Monitors]
    EAR[Headphones]
    MIC[Microphone]
  end
  subgraph YOU[Your session]
    LINK["<b>Seat.exe link</b><br/>reads the mouse, keyboard and microphone"]
    SHOW["<b>seatview show</b><br/>full-screen window"]
    SPEAK["<b>seatview speak</b>"]
  end
  subgraph CHILD["Child session (the other person's account)"]
    DESK[Desktop, game]
    SEND["<b>seatview send</b><br/>Desktop Duplication"]
    HEAR["<b>seatview hear</b><br/>WASAPI loopback"]
  end
  KM --> LINK -- "RDP input" --> DESK
  MIC --> LINK -- "RDP audio input" --> DESK
  DESK --> SEND -- "shared GPU texture" --> SHOW --> MON
  DESK --> HEAR -- "named pipe, 10 ms chunks" --> SPEAK --> EAR
```

| Track | Path | Why this way |
|---|---|---|
| Session | `WTSEnableChildSessions`, FreeRDP as a windowless client | No `termsrv` patch: a child session is allowed on a desktop Windows |
| Input | The seat's mouse and keyboard get Windows' own empty driver, `umpass.inf`. We read their HID reports and send them as RDP input. USB and Bluetooth look the same here | Your session never sees them. Not flagged as injected, relative mouse works, so the camera turns normally |
| Picture | Desktop Duplication inside, a shared keyed-mutex texture, a borderless window outside | The frame never leaves the graphics card |
| Sound | WASAPI loopback inside, a named pipe, WASAPI outside | About 40 ms instead of about 300 ms through RDP |
| Microphone | WASAPI outside, the RDP audio input channel | Windows itself makes the recording device in the seat, so no driver. Open only while a program there records |

A small Windows service opens and closes the seat, restarts whatever falls over and puts everything back.
A tray icon opens and closes it, in English and 15 other languages; [one more](src/lang) is one text file. *Quit the program* there starts the service afresh, *Second seat* in the Start menu brings the icon back.

## What it changes in Windows

| While the seat is open, restored on close (or at the next service start after a crash) | Stays until you uninstall |
|---|---|
| Two registry values: `DWMFRAMEINTERVAL` = 15, `PromptOnSecureDesktop` = 0 (UAC prompts are not dimmed, otherwise they would black out both seats) | The `Seat` service, the tray icon in autostart and a shortcut in your Start menu |
| Child sessions are enabled | Crash dumps for `svchost.exe`, kept in `ProgramData\Seat\crash` |
| The seat's monitors are moved to touch yours only at a corner, so your mouse cannot wander there | The other user may unlock a remote session (`SeRemoteInteractiveLogonRight`); uninstalling does **not** take this one back |
| The seat's keyboard and mouse use the UmPass driver, a part of Windows that does nothing | |

## What it does in practice

One PC (Ryzen 7 3700X, RTX 3080 Ti limited to 250 W, Windows 11 Pro 26300), measured in December 2026, mostly single runs:

- Two WoW Forever clients on the one 3080 Ti for 2 h 20 min, second seat at 2560×1440: median 87 fps, 5% low 59, no disconnects.
- Factorio on the second seat: an hour, median 101 fps.
- Input: median 0.4 ms from our sender to the program in the seat. Sound: 38 ms from one output to the other. Microphone: 18 ms later in the seat than in the first session, and the same sound.
- The Snipping Tool works in the first seat and does not dim the second one.
- Your own app that opened under the second person's picture comes to the screen with your mouse as soon as you switch to it. Programs run as administrator stay
  where they are: Windows does not let us move them.

## Limits

- **Two seats, not more.** Windows allows one active child session.
- **Several monitors for the second seat are new.** They work with two on our PC, Factorio on one of them at 70–110 fps, and in a test machine. The way to get them is undocumented, and we have tried one graphics card. If the connection to the seat drops, the second monitor may stay black: close the seat and open it again.
- The second seat can play through several sound outputs at once, but has one microphone.
- The seat lives inside your session: sign out and it closes.
- **Windows build matters.** Signing in a *different* user was refused on 26300.9457 and works on 26300.9974. We tested Windows 11 Pro and Home (26300.10251).
- The second account needs a password.
- **Steam expects to run once per PC.** Opening it on one seat can close it, with its game, on the other. Two accounts at once take some work.
- Games can tell that they run in a remote session (`SM_REMOTESESSION`). WoW and Factorio do not mind. Kernel anti-cheats: not tested.
- Bluetooth is experimental: it works with a virtual Bluetooth mouse and keyboard in a test machine, we have not tried real ones. A cable or their own USB receiver is the safe choice.
- A mouse that shares a USB receiver with yours cannot move alone. Two identical keyboards or mice are told apart by their USB port: after moving the second person's one to another port, run the setup again.
- A precision touchpad on the second person's keyboard does not move their cursor.
- Of the input devices only a keyboard and a mouse move to the seat. Gamepads do not, and we have not tried them.
- Not tested: Win+L, sleep. Other people's hardware: one report so far, everything works.
- The binaries are not signed, so Windows warns about an unknown publisher. Defender's machine learning sometimes takes them for a trojan: a small unsigned
  program that runs as SYSTEM and moves keyboards between drivers does look like one. On 31 December it began to quarantine the 0.1.3
  setup in our clean test VM, though the same file had passed the night before. Microsoft removed that detection the same day, and did the same for 0.1.4 before its release. A new release can
  run into it again.

## Install

[View all releases](../../releases)

| Platform | Download | Run |
|----------|----------|-----|
| **Windows x64** | [SecondSeat-x64.7z](../../releases) | Run installer → launch Second seat |

## Trying it

1. Run the installer.
2. Drag what belongs to the second person to the right. Move a mouse, press a key or play a sound, and its card lights up. Point at the monitors, and each shows its number.
3. Choose their Windows account, or type a name and a password for a new one.
4. Press *Install*, then *Open* in the tray icon.

![The setup window: two columns, You and Second seat, with the monitors, mice, keyboards, sound outputs, microphones and the Windows account of each](media/setup.png)

*Settings* in the tray icon changes the choice while the second seat is closed. To uninstall: Settings > Apps.

If a keyboard or mouse stays dead after a crash, choose *Quit the program* in the tray icon or reboot: either gives the devices back.

## Privacy

This program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it.
It has no telemetry and no update check. Its Remote Desktop connection stays inside the PC.

## Related work

- OpenStreamMS: local seats and Moonlight streaming, more than two seats, an installer. Needs Windows to allow several sessions.
- Duo: streaming to several people at once.
- RETSAR: also builds on child sessions.

Made by a human and Claude, mostly for the fun of the road. MIT license.

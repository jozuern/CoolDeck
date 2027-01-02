# CoolDeck

A small Windows app that controls DeepCool SPARTACUS cooling hardware in place of the DeepCool app: pump, fans, lights and the screen on the cooler. One C# file, no packages, no installer.

![The window of CoolDeck](docs/window.png)

> **Warning: this controls the pump and fans that cool your PC.**
> It was written for one PC and has only been tested on the hardware listed below. Other models may use other messages. Use it at your own risk and watch your temperatures. There is no warranty (see [LICENSE](LICENSE)).

This is a private project. It is not made, checked or supported by DeepCool, ASUS, MCHOSE or Shelly; their names belong to them.

## What it does

- **Radiator fans** by processor temperature.
- **Pump** at a fixed speed, 60 to 100 %.
- **Case fans** on the Linker's outputs EXFAN_1 and EXFAN_2, by the hotter of processor and graphics card.
- **Four fan curves** you can drag in the window: radiator and case fans, each for normal use and for Quiet mode.
- **Alarm** when the pump or a group of fans stands still, the pump turns too slowly, the cooler stops answering or the processor gets too hot without much load. If nobody reacts to a pump that stands still, the PC is shut down.
- **Log**: one line a minute with temperatures, power and speeds, as a CSV file per day.
- **Light** connected to the Linker (pump and case fans): fixed, breathing, rainbow or off. The logo on the ASUS mainboard listed below gets the same colour.
- **Cooler screen** (480 x 480): processor temperature, load, power and memory.
- **Quiet and Performance mode**, chosen by the active Windows power plan.
- **Cooling before anyone signs in**, if you set it up (see below).
- **CasePower**, a second small program for the display of the CH690 Digital case: shows the PC's real power draw, measured by a Shelly plug, and temperature, load and fan speed of an NVIDIA graphics card.

<img src="docs/screen.png" width="240" alt="The picture on the cooler screen">

Both pictures come from `CoolDeck.exe preview`; the small graphs in them show sample data.

## Tested hardware

| Device | USB | Used for |
|---|---|---|
| DeepCool SPARTACUS (360/420 series), Linker | 3633:002D | pump, fans, light |
| DeepCool SPARTACUS (360/420 series), screen | 3633:0027 | cooler screen |
| DeepCool CH690 Digital | 3633:001B | case display (CasePower) |
| ASUS ROG STRIX B850-F GAMING WIFI7 NEO | 0B05:1CD2 | logo light only |
| MCHOSE MagDock (mouse dock) | 3837:1012 | goes dark in Quiet mode, then gets its own light back |
| Shelly Plug S Gen3 | network | power draw (CasePower, only read) |

Tested on one PC with one cooler of this series and an NVIDIA graphics card. Only the Linker is required; for the other devices CoolDeck just keeps looking.

## Requirements

- 64-bit Windows; tested only on Windows 11. The compiler and .NET Framework 4 are part of Windows.
- **The DeepCool app has to stay installed** (in `C:\DeepCool`), but does not have to run. CoolDeck reads the temperatures from its Windows service "JZFS Sensor Bridge Service". Without that service pump and fans run at 100 %.
- No driver of its own, and no admin rights except once for `autostart.ps1`, if you want to use it.
- ASUS Armoury Crate must not run at the same time if you have the mainboard above.

## Build and start

```
.\build.cmd
.\CoolDeck.exe selftest | more
.\CoolDeck.exe
```

`selftest` changes no settings on any device. It reports `WRONG` for hardware you don't have; a missing cooler screen is only a note. To build again later, quit CoolDeck and CasePower first.

While the DeepCool app runs, CoolDeck sends nothing to the cooler; the mainboard logo and the mouse dock are controlled all the same. The button **Take over from the DeepCool app** closes that app and makes CoolDeck start with Windows instead. The same button gives everything back. If the DeepCool app is not running, CoolDeck takes control as soon as it starts.

## Cooling before anyone signs in

CoolDeck usually starts when you sign in. After a power cut, for example, the PC can run for a long time before that. `autostart.ps1` makes a Windows task that starts the cooling together with the PC:

```
pwsh -File autostart.ps1
pwsh -File autostart.ps1 -Remove
```

The second line takes the task away again. Both ask for admin rights; the task itself runs as you, with your usual rights and without a saved password. It needs CoolDeck to start with Windows as well (**Take over from the DeepCool app**), otherwise it ends at once.

Until you sign in there is only the cooling, the log and the shutdown when the pump stands still. The window, the warnings, the cooler screen, the case display, the mainboard logo and the mouse dock need someone who is signed in. Then the usual CoolDeck takes over. Until DeepCool's service gives the first temperature, for up to 30 seconds, the cooler runs as it does without any program.

The task and the change to the usual CoolDeck were tested while someone was signed in. A real start of the PC without signing in and the shutdown in this mode have not been tested yet. The script was only used with PowerShell 7.

## Safety rules in the code

- The pump never runs below 60 %.
- With the processor at 85 °C or more, or without a temperature for 6 seconds, pump and all fans go to 100 %, in every mode.
- With the graphics card at 85 °C or more the case fans go to 100 %. Without its temperature they run at 50 % or more.
- On quitting, CoolDeck sets the pump to 100 %, the radiator fans to 85 % and the case fans to 60 %.
- If the program crashes, or its cooling loop shows no sign of life for 30 seconds, a second process starts it again.

## Alarm

| What | When | What CoolDeck does besides the warning |
|---|---|---|
| Pump stands still | below 500 rpm for 8 seconds | all fans at 100 %; the pump then stays at 100 % until CoolDeck is started again |
| Cooler does not answer | nothing from the Linker for 30 seconds | keeps trying to connect |
| Processor too hot | 90 °C or more for 30 seconds while it uses less than 120 W | pump and fans are at 100 % by then |
| Radiator fans stand still | below 250 rpm for 20 seconds | radiator fans at 60 % or more until CoolDeck is started again |
| Pump too slow | below 2000 rpm for 60 seconds | pump at 100 % until CoolDeck is started again |
| Case fans stand still | below 250 rpm for 20 seconds | nothing else |

At 120 W or more a hot processor gives no warning: a Ryzen 7 9850X3D reaches 95 °C under a heavy load even with a healthy cooler, and slows itself down there. If its power can't be read, the temperature alone decides.

The warning is a message from Windows, a sound once a minute until you open the window, and a red picture on the cooler screen, also in Quiet mode or with the screen switched off. After you have opened the window, the last three only show there, until CoolDeck is started again. `CoolDeck.exe send alarm test` shows a warning for 10 seconds. Only the one for the processor also applies while the DeepCool app is in control.

**If the pump stands still and nobody opens the window for 5 minutes, CoolDeck shuts the PC down.** Windows announces it one minute before and then closes all programs without asking; opening the window or `shutdown /a` stops it. `pump_shutdown=0` in the settings switches this off.

Fans only count once they have turned at 500 rpm or more, so outputs with nothing connected give no alarm. That is noted in `CoolDeck.ini` as `fans_seen` and `case_fans_seen`; delete the line if you take the fans out. CoolDeck knows one speed for the radiator fans and the higher one of EXFAN_1 and EXFAN_2 for the case fans, so a single fan that fails among others is not noticed.

This is a help, not a protection you can rely on: it only works while Windows and CoolDeck run.

## Log

The files are in `%LOCALAPPDATA%\CoolDeck\log`, one per day, and are deleted after 90 days. The button **Log** opens the folder. Besides the line a minute there is one for every change of state, for example an alarm or a restart. Columns are separated by semicolons.

## Settings

`CoolDeck.ini` next to the program, read at the start. All entries are optional; the window saves its own settings there too. Curves are `temperature:percent` pairs, 20 to 100 each; temperatures have to rise and percentages must not fall.

| Entry | Default | Meaning |
|---|---|---|
| `fans` | `30:40 45:50 54:71 60:85 68:100` | radiator fans |
| `quiet_fans` | `30:20 62:20 72:40 80:75 84:100` | radiator fans in Quiet mode |
| `case_fans` | `30:20 45:28 60:40 70:50 80:75 85:100` | case fans |
| `quiet_case_fans` | `30:20 60:20 70:35 80:65 85:100` | case fans in Quiet mode |
| `pump`, `quiet_pump` | `100`, `60` | pump in percent, 60 to 100 |
| `pump_slow` | `2000` | alarm below this pump speed in rpm, 0 = off. The tested pump turns at about 2,800 rpm at 60 % and 3,300 at 100 % |
| `pump_shutdown` | `5` | minutes until the PC is shut down when the pump stands still and nobody reacts, 0 = never |

The button **Usual curve** sets the shown curve to its default and keeps yours as `fans_mine`, `quiet_fans_mine` and so on. Press the button again, now called **My curve**, to get it back.

## CasePower and your network

CoolDeck starts `CasePower.exe` if it is in the same folder. CasePower only reads from the plug and never switches it. While it knows no plug, or the plug does not answer, it searches your home network for one every 5 minutes (port 80 of all addresses that begin like yours). `CasePower.exe find` does that once by hand; with several plugs, write the right address into `CasePower.ini` as `plug=ADDRESS`.

If you don't have this case, delete `CasePower.exe` or press **Turn the case display OFF** in CoolDeck.

## Quiet and Performance mode

CoolDeck follows two Windows power plans with fixed numbers. Quiet slows pump and fans and turns the lights and both displays off. Performance keeps the pump at 100 % and uses the usual fan curves; the speed comes from the power plan itself. With any other plan CoolDeck works as usual. The source comments mention "DeckTool", a private Stream Deck helper that makes these plans; it is not part of this repository. You can make them yourself in the Command Prompt:

```
rem Quiet: no processor boost, no sleep when idle
powercfg /duplicatescheme SCHEME_BALANCED 6f0c9a52-3b1e-4d0a-9d55-1f2a7c8e4b01
powercfg /changename 6f0c9a52-3b1e-4d0a-9d55-1f2a7c8e4b01 "Quiet"
powercfg /setacvalueindex 6f0c9a52-3b1e-4d0a-9d55-1f2a7c8e4b01 SUB_PROCESSOR be337238-0d82-4146-a960-4f3749d470c7 0
powercfg /setacvalueindex 6f0c9a52-3b1e-4d0a-9d55-1f2a7c8e4b01 SUB_SLEEP STANDBYIDLE 0

rem Performance: highest processor speed, no sleep when idle
powercfg /duplicatescheme SCHEME_BALANCED 6f0c9a52-3b1e-4d0a-9d55-1f2a7c8e4b02
powercfg /changename 6f0c9a52-3b1e-4d0a-9d55-1f2a7c8e4b02 "Performance"
powercfg /setacvalueindex 6f0c9a52-3b1e-4d0a-9d55-1f2a7c8e4b02 SUB_PROCESSOR PROCTHROTTLEMIN 100
powercfg /setacvalueindex 6f0c9a52-3b1e-4d0a-9d55-1f2a7c8e4b02 SUB_SLEEP STANDBYIDLE 0

rem switch
powercfg /setactive 6f0c9a52-3b1e-4d0a-9d55-1f2a7c8e4b01
```

## Commands

`CoolDeck.exe send ...` talks to the running program: `state`, `light fixed R G B`, `light breathing R G B`, `light rainbow`, `screen on`, `screen off`, `screen reset`, `alarm`, `alarm test`, `show`, `quit`. `alarm` answers `ok` alone when nothing is wrong.

`screen reset` starts the picture on the cooler screen anew, in case the screen is stuck at its logo. CoolDeck also does that after waking up from sleep. It has not solved a real case yet: the one time it was needed, the DeepCool app got no picture either.

## Where the message formats come from

- Linker and cooler screen: [Foresko/spartacus-control-center](https://github.com/Foresko/spartacus-control-center), which names gnumbix/deepcool-spartacus-cpp-lib as its own source. The Linker's message was compared with what the DeepCool app sends.
- Case display: [Nortank12/deepcool-digital-linux](https://github.com/Nortank12/deepcool-digital-linux) (GPL-3.0).
- Mainboard logo: [merge request 3726](https://gitlab.com/CalcProgrammer1/OpenRGB/-/merge_requests/3726) of OpenRGB (GPL-2.0).
- Mouse dock: [HyperBeats/mchose-lite](https://github.com/HyperBeats/mchose-lite) and [mansur54321/mchose-hub-rust](https://github.com/mansur54321/mchose-hub-rust) (both MIT).
- Temperatures: found by examining DeepCool's sensor service, so that other programs can read them too.

## License

[GPL-3.0](LICENSE)

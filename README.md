<img src="docs/images/logo.png" alt="" width="96" align="right">

# Observatory Planner for N.I.N.A.

A plugin for [N.I.N.A.](https://nighttime-imaging.eu/) 3.2 that runs an observatory unattended, SGP style. You plan targets in a simple panel; the plugin does the rest every night:

- **With a safety monitor:** waits until it is safe, then powers up, connects, cools, opens the dome and unparks, images your targets in priority order, and shuts everything down when it turns unsafe or the night is done. When it is safe again it resumes where it stopped.
- **With the dome shutter (Run with dome):** for a hosted observatory where the host runs the dome. The dome shutter being open is the safety signal; the planner never opens or closes the dome (those steps are switched off), parks when the shutter leaves Open, and resumes when it is open again. It does not protect against weather by itself.
- **Manual (without a safety monitor):** one pass through the targets per Run, starting at astronomical dusk.

The four stages of the night are ordinary Advanced Sequencer instruction sets you can edit with any instruction, including ones from other plugins:

1. **Begin** – when it becomes safe (power on, connect, cool, open dome, unpark)
2. **Start of each target** – slew / center, start guiding
3. **While imaging** – triggers such as dither, autofocus after filter change, meridian flip
4. **End** – when unsafe or finished (stop guiding, park, close, warm, disconnect, power off)

![The Observatory Planner panel while imaging](docs/images/screenshot-targets.png)

**Videos:** an [introduction to how the plugin works](https://youtu.be/LEYGHlYupvo) and [the plugin in action](https://youtu.be/db5MXiHAjbA).

## Features

- Target list with simple states (▶ imaging, ‖ paused, ■ stopped, ✔ complete), rotation (also from the Framing Assistant), exposure rows (Light, Dark, Bias, Flat) with priority and repeat, progress saved after every frame
- Target Settings with Slew now / Center now (collision warning for low targets, unparks a parked mount), from Framing Assistant or planetarium; start / end by altitude or clock time, SGP style: one lock picks which stays constant, editing one updates the other at once; the planner then works with the clock time of tonight (an altitude becomes the time the target reaches it, on the same side of the meridian as the time you typed), and only the limits you tick count
- Status line: under the stages the panel says what the planner is doing (Slewing to M 33, Cooling the camera, M 33: OIII 300 s, exposure 76 of 200).
- Start and end chips show both the clock time and the altitude (starts at 18:55 · 52° altitude); the Imaging tab icon is the plugin logo
- Night preview: plays the night forward for the ticked targets with the planner's own rules (a timeline, the steps in order, warnings for targets that cannot run or finish), for tonight or the next night
- Planning tools: 24-hour altitude chart for tonight; click to set the start, right-click to set the end; your NINA profile's custom horizon is drawn as a brown area (in the direction the target is in at each time)
- One Pause for the whole run (Pause now / after this step), then Start sequence: continues an interrupted 1 Begin, restarts guiding or runs 2 Start of target again as needed
- Weather: 4 End on unsafe, or close up and wait (park, close the dome, keep the camera cold) until a time limit or a chosen dawn; a Night setting (NINA's twilight names, can be turned off) keeps imaging out of daylight
- Guiding: autofocus after 1 Begin and on filter change (planner trigger), guide star lost handling, guiding error check in pixels
- 4 End always runs when a step stops NINA's sequence; failed 4 End steps are shown; PHD2 and the mount software (e.g. GS Server) close on disconnect
- GS Server: automatic mount recovery after a crash (reconnect, AutoHome with the home sensors, continue) and a GS Server AutoHome instruction
- Countdowns, wait after safe, gap handling between targets, manual autofocus before the next frame, closable warnings, Info (!) page about editing during a run
- The panel fits any dock, wide, narrow or tall (the Targets tab fills the height): buttons turn into menus, exposure rows wrap and the target list moves above the details when it is narrow; collapsible sections; a text size option; an Info (!) guide from scratch
- Colour cameras (no filter wheel) and NINA's Manual Filter Wheel (the run pauses for a filter change instead of blocking); a camera rotator also without plate solving; a flat panel's cover and light are set for light, flat and dark frames
- Per-profile target lists, workflows and options; the last workflow is reopened at startup and shown in the Advanced Sequencer; optional auto-start when NINA starts

## Screenshots

**Targets:** the target list, the exposure rows and their progress.

![Targets tab](docs/images/screenshot-targets.png)

**Sequence:** the four stages of the night, each an Advanced Sequencer instruction set you can edit.

![Sequence tab with the four stages](docs/images/screenshot-stages.png)

**Options:** run mode, weather, what happens when it turns unsafe, and more.

![Options tab](docs/images/screenshot-options.png)

**Getting started:** the in-app guide, step by step.

![The in-app Getting started guide](docs/images/screenshot-getting-started.png)

**Planning tools:** the 24-hour chart for a target, with its start and end times (and your custom horizon, when the NINA profile has one).

![Planning tools chart](docs/images/screenshot-planning-tools.png)

## Requirements

- N.I.N.A. 3.2.0.9001 or later (Windows, .NET 8)
- To build: .NET SDK 8 or later

## Install

In N.I.N.A.: Plugins › Available › **Observatory Planner** › Install, then restart N.I.N.A.

## Build and install from source

```powershell
dotnet build NINA.ObservatoryPlanner.slnx -c Release
```

Copy `src\NINA.ObservatoryPlanner\bin\Release\net8.0-windows\NINA.ObservatoryPlanner.dll` into
`%LOCALAPPDATA%\NINA\Plugins\3.0.0\Observatory Planner\` and restart NINA. The panel is on the Imaging tab (**Observatory Planner**).

## Tests

Unit tests (engine, scheduling, astronomy, dialogs):

```powershell
dotnet test NINA.ObservatoryPlanner.slnx
```

A simulation harness runs the real planner engine against a simulated observatory (power, dome, mount, guiding, camera) through
seeded random nights: weather changes, targets, options, pauses, stops and hardware faults. Each night is checked against invariants
(no frame or dome opening while unsafe, 4 End after every 1 Begin, everything shut down at the end, consistent frame counts, ...).
It runs with `dotnet test` (25 nights per test); for a bigger sweep set `OP_FUZZ_SEEDS`, and replay one night with
`OP_REPLAY_SEED=n` (`OP_REPLAY_FAULTS=1`, `OP_REPLAY_ACTIONS=1`) on the explicit `Replay` test.

End-to-end tests in a real NINA with the ASCOM OmniSim simulators and a scripted safety monitor (Python 3). They use a separate test profile and never touch your own:

```powershell
powershell -File tools\e2e\run_e2e.ps1 -Scenario safety   # also: nosafety, ui, negative, timing, single, pause, restart
```

To try the plugin by hand on the simulators: `tools\manual\Start-SimulatorNina.ps1`, and switch the weather with `tools\manual\Set-Safe.ps1 -Safe` / `-Unsafe`.

## Releases

See [CHANGELOG.md](CHANGELOG.md). How a release is built and submitted to N.I.N.A.'s plugin list: [PUBLISHING.md](PUBLISHING.md).

## License

[Mozilla Public License 2.0](LICENSE)

## Support

Questions, bug reports and ideas are welcome:

- Open an issue: https://github.com/nikunj3685/nina-observatory-planner/issues
- Email: nikunj3685@gmail.com

When reporting a problem, please attach the N.I.N.A. log (`%localappdata%\NINA\Logs`) and the planner log from the night.

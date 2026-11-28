# Contributing

Thanks for helping. This page gets you from a clone to a running build, and lists the few rules the project keeps.

## Before you start

Check [docs/dev/](docs/dev/) first. Read [STATUS.md](docs/dev/STATUS.md) for the current action and [TODO.md](docs/dev/TODO.md) for pending work. Consult the guides relevant to your task. 

## Build and run

Use the [.NET SDK 10](https://dotnet.microsoft.com/download) or later as configured in `global.json`. Run these commands from the repository root.

```powershell
dotnet build VRMotionRecorder.slnx -c Release
dotnet test --solution VRMotionRecorder.slnx -c Release --no-build
dotnet run --project src/Vrmr.App -c Release
```

On Windows, `build.cmd` publishes the app to `dist\VRMotionRecorder.exe`. Other build output goes to `artifacts/`. See the [validation guide](docs/dev/validation.md) for focused test suites, private test data, desktop checks and integration packaging.

## Project boundaries

See the [architecture guide](docs/dev/architecture.md) for the project map and data flow. Keep shared libraries independent of the apps and keep the CLI buildable across platforms. Desktop UI work belongs in the Avalonia app. Read the [Blender](integrations/blender/README.md) or [Unity](integrations/unity/com.vrmr.motion-bridge/README.md) integration guide before changing its package.

- Design the main capture workflow for SteamVR alone, including avatar selection, tracker assignment, calibration, recording and export. VRChat OSC, HUMR and video player integration are optional. Keep device and settings access read-only and preserve explicitly enabled face replay.
- Preserve raw recordings and deterministic solves. Store the calibration inputs needed to reproduce standalone motion in the take. The take format may change during development without supporting earlier files.
- Keep capture, solving and drawing free of per-frame allocations. Run solves, file reads and exports off the UI thread, and redraw only when needed.
- Keep personal recordings, scenes, avatar assets, exports, screenshots of paid avatars, machine paths and identifiers out of commits. Check the diff even when `.gitignore` covers the file types.
- Change the source or generator for build and package outputs. Preserve Unity `.meta` files byte for byte unless the task requires a metadata change. Retain third-party headers and update [the notices](THIRD_PARTY_NOTICES.md) when adding third-party code.

## Checking solved motion

For changes that could affect motion, [compare solved motion before and after the change](docs/dev/validation.md#compare-solved-motion).

## Submitting changes

Run the applicable CLI checks and review changed code against the [code style guide](docs/dev/code-style.md), including the Avalonia conventions and solver exceptions. Add or update tests for behaviour changes and bug fixes.

Use [Conventional Commits](https://www.conventionalcommits.org/) with a short imperative subject. Explain the reason in the body when useful.

## Reporting a problem

Use the issue templates. For tracking or solve problems, a short take can help reproduce the issue. Review the [recording privacy guidance](SECURITY.md#sharing-a-recording) before attaching one.

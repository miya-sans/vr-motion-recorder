# Validation

Run commands from the repository root with the .NET SDK selected by [global.json](../../global.json). Choose checks that exercise your change and report any warnings, skipped tests or checks you could not run. For documentation-only changes, check the affected links and review the diff.

## Build and run all tests

```powershell
dotnet build VRMotionRecorder.slnx -c Release
dotnet test --solution VRMotionRecorder.slnx -c Release --no-build
```

The Release build compiles the solution and runs the SDK and project analyzers. The second command runs all three test projects using the Release build output. For C# changes, also run the whitespace and style checks in the [code style guide](code-style.md#verify-from-the-command-line).

On Windows, `build.cmd` publishes `dist\VRMotionRecorder.exe`. `build.cmd test` builds and tests the solution before publishing. Building, testing and reviewing saved takes work with SteamVR and VRChat closed.

## Run a focused test suite

- `dotnet test --project tests/Vrmr.Tests -c Release` covers shared libraries, including motion solving with synthetic takes, take and scene files, settings, avatars and capture logic.
- `dotnet test --project tests/Vrmr.Render.Tests -c Release` covers rendering logic and offscreen rendering. The GPU tests skip if OpenGL ES 3 through ANGLE is unavailable.
- `dotnet test --project tests/Vrmr.App.Tests -c Release` covers desktop services and workflows such as setup, playback, editing and export, plus offscreen UI checks using Avalonia.Headless and Skia. [LiveSourceTests](../../tests/Vrmr.App.Tests/LiveSourceTests.cs) uses simulated inputs to check Live, the source pills and recording, including the SteamVR connection cycle.

Some app tests skip unless `VRMR_PRIVATE_DATA` points to a folder containing copies of real `.vrmr` takes at its root or under `Recordings`. On Windows, the tests fall back to the user-level setting if the process setting yields no takes. The Settings mesh tests also need the corresponding avatar assets under `Avatars`. Run `build.cmd avatar-meshes` to run the two mesh tests and treat skips as failures.

The sound tests in `AudioDeviceTests` play short beeps and skip unless `VRMR_AUDIO_TESTS=1` on Windows 11 with an output device. They record the test process's own sound, so other sounds playing do not disturb them. Set `VRMR_AUDIO_PROGRAM` to a program that is playing music, such as `cloudmusic` or `Spotify`, to also record about 4 s of it into a take and check that playback matches the recording. The simulated sound tests in `TakeAudioTests` and `AudioPlaybackTests` always run.

Set `VRMR_SHOTS` to an output folder to save PNGs from screenshot tests. Keep private fixtures and screenshots containing avatar assets or take names out of commits.

## Check the desktop app manually

```powershell
dotnet run --project src/Vrmr.App -c Release -- --data artifacts/app-scratch --no-capture
```

Use this launch to try UI and saved-take workflows against a scratch data folder with live capture disabled. For viewport performance changes, use the desktop app's [viewport benchmarks](../usage.md#viewport-benchmarks).

### Check SteamVR-only Live transitions

Close VRChat and SteamVR. Launch the build under test with live capture enabled. In **Settings → Sources**, make sure **Record SteamVR devices** is enabled, then open **Live**. Keep the recorder open throughout the check.

1. **Connect.** Confirm Live shows **Waiting for VRChat or SteamVR** and the SteamVR pill shows **waiting**. Start SteamVR. The waiting message should clear when SteamVR connects. With devices on and tracked, move a controller or headset and check that the 3D scene follows it. Check that the SteamVR pill and its details reflect the device state.
2. **Exit.** Exit SteamVR. Check that the SteamVR markers and play area clear, the waiting message returns, and both the viewport status and the SteamVR pill details reflect the disconnect.
3. **Reconnect.** Start SteamVR again. Check that the waiting message clears, the device poses update in Live, and the SteamVR pill returns to its connected device status.

## Check the CLI and integrations

- `dotnet build src/Vrmr.Cli/Vrmr.Cli.csproj -c Release` checks that the CLI and its library dependencies compile. [CI](../../.github/workflows/ci.yml) runs this build and the shared library tests on Linux, and builds, tests and publishes the desktop app on Windows.
- `python integrations/package.py dist` checks packaging and writes the Blender extension zip, single-file add-on and Unity package tarball. Check add-on behaviour in [Blender](../../integrations/blender/README.md#install) and check compilation and behaviour in a compatible [Unity](../../integrations/unity/com.vrmr.motion-bridge/README.md#install) project for changes to the respective integrations. The CI integration job checks packaging.

## Compare solved motion

For changes that could affect solved motion, run `vrmr dump <takesDir> <outDir>` before and after the change on copies of the same takes. Compare the two output directories with `python tools/compare_dumps.py <before> <after>`. Behaviour-preserving changes must produce `IDENTICAL`. For intentional changes, report what changed, by how much and how you measured it. If suitable takes were unavailable, report that in the validation results.

## Historical measurements

These measurements document specific earlier comparisons and can help identify what to measure again. The full audit notes and project checklist are preserved in Git (`git show 61c4d2d:docs/dev/validation-history.md`).

- **Solver and exports.** During the .NET migration, dumps were bit-identical on ten takes and a test scene. FBX, Unity `.anim` and manifest content matched the previous build. The solve was about 1.7 times faster on .NET 10 than on .NET Framework.
- **Renderer.** In a comparison on one take across nine frame and camera pairs, GPU silhouettes had at least 0.9999 intersection over union with the previous renderer. Average colour differences were within 3/255.
- **Humanoid conversion.** Earlier Unity experiments measured the muscle-to-rotation model within 0.00007° over 871 poses on 24 skeletons. See the [export checklist](TODO.md#export-and-import) for playback verification.

# Phase 0 — Sapera LT API verification

Reflected `C:\Program Files\Teledyne DALSA\Sapera\Components\NET\Bin\DALSA.SaperaLT.SapClassBasic.dll` (v9.12.00.2431) with `MetadataLoadContext`. Full surface in [SaperaApi.md](SaperaApi.md).

## Spec's "STRICTLY FORBIDDEN API MISTAKES" — all verified

| Spec claim | Verified? | Evidence in SaperaApi.md |
|---|---|---|
| `SapView.HorzScrollPosition` is GET-only; use `OnHScroll(int)` | ✅ correct | line 900 (GET only), 949 (`OnHScroll(Int32)`) |
| `SapView.RangeMin/RangeMax` are GET-only; use `SetParameter(Prm.RANGE, max)` | ✅ correct | lines 911-913 (`Range` GET+SET, `RangeMin`/`RangeMax` GET only), 4195 (`Prm.RANGE = 1179652`) |
| `SapAcquisition.Prm` does NOT contain `GAIN`, `OFFSET`, `TAP_OFFSET` | ✅ correct | full enum lines 1917-2231 — none of these tokens exist |
| `SapBufferWithTrash` has no `NumTrashed` | ✅ correct | only property is `TrashType` (line 766) |
| `SapManager.GetLastStatus()` does NOT exist | ✅ correct | real surface: `SapManagerBase.LastStatusMessage` (static GET, line 5866) and `SapManagerBase.LastStatusCode` (static GET, line 5865) |
| `SapAcqDevice(SapLocation, bool)` — bool is `readOnly`, not `useGenICam` | ✅ correct | constructor signature `SapAcqDevice(SapLocation location, Boolean readOnly)` line 448; matched by `ReadOnly` property line 476 |
| `SapFlatField.ComputeOffset(buffer, n)` is obsolete; use `NumLinesAverage` then `ComputeOffset(buffer)` | ⚠️ both overloads exist | `ComputeOffset(SapBuffer)` and `ComputeOffset(SapBuffer, Int32 numImages)` both present (lines 1018-1019). Spec's preference for the single-arg version is policy, not a missing API. For line-scan use `NumLinesAverage` property (line 1003) before the single-arg call. |

## Additional gotchas I'm adding to the guard list

1. **SapBuffer C++/CLI metadata aliasing.** Several `SapBuffer` properties appear *twice* in the reflected surface (e.g., `CounterStamp`, `DeviceTimeStamp`, `HostCounterStamp`, `Mapped`, `Page`, `State`, `SpaceUsed`). This is a C++/CLI mixed-mode artifact — the C# compiler will bind cleanly. Just be aware reading the API dump. Same with `SapFlatFieldStats`.
2. **No dedicated trashed-frame counter.** To track trashed frames for the telemetry bar, hook `SapTransfer.XferTrashNotify` or check `SapXferNotifyEventArgs.Trash` in `XferNotify`. Don't expect a `TrashCount` property.
3. **FIFO depth on transfer = `SapTransfer.Prm.NB_INT_BUFFERS`** (and `NB_INPUT_FRAMES` / `NB_OUTPUT_FRAMES`). There's no `Fill` or `Depth` shortcut — read via `GetParameter`.
4. **Camera gain/offset on legacy Camera Link.** `SapAcqDevice.Prm` is tiny — only LABEL/UPDATE_FEATURE_MODE/CONFIG_NAME/MODE_NAME/NUM_PORTS. Gain/Offset on the camera *must* go through GenICam features (`GetFeatureValue("Gain", out d)`/`SetFeatureValue("Gain", d)`). For frame-grabber-side digital gain there is `SapAcquisition.Prm.BRIGHTNESS` / `CONTRAST` / `WB_GAIN_*` — different thing, only useful as a fallback.
5. **SapView HWND attach.** Two paths: (a) pass a WinForms `Control` to the constructor — `SapView(SapBuffer, Control)` (line 884); (b) use `SetParameter(Prm.HWND, hwnd)` (line 4189). For the WPF/`WindowsFormsHost` pattern we'll use (a).
6. **`SapAcqDevice.LoadFeatures(string)` ≠ CCF.** It loads a GenICam-XML feature file, not the frame-grabber CCF. The CCF goes into the `SapAcquisition(SapLocation, string configFileName)` constructor (line 356) or the `SapAcqDevice(SapLocation, string configFileName)` constructor (line 447) — Sapera figures out which.
7. **Zoom is not a single property.** Set zoom via `SapView.SetScalingMode(float horz, float vert)` (line 962) or `SetScalingMode(Rectangle src, Rectangle dest)` (line 961). Read back via `ScalingZoomHorz`/`ScalingZoomVert` (GET only).
8. **Frame rate stats are on a snapshot object.** Call `SapTransfer.UpdateFrameRateStatistics()` first, then read `SapTransfer.FrameRateStatistics` (returns `SapXferFrameRateInfo` with `LiveFrameRate`, `IsLiveFrameRateAvailable`, `IsLiveFrameRateStalled`, `BufferFrameRate`).
9. **Encoder count parameter exists** — `SapAcquisition.Prm.SHAFT_ENCODER_COUNT` (value 119144456, line 2229). Read with `GetParameter(Prm.SHAFT_ENCODER_COUNT, out int)`.
10. **`SapFeature` is GenICam metadata, separate from `SapAcqDevice`.** Construct `SapFeature(SapLocation)` and pass it to `acqDevice.GetFeatureInfo(name, feature)` to inspect a feature's access mode/type/min/max/enum values. Don't try to read the value through `SapFeature` — values come from `acqDevice.GetFeatureValue(...)`.

## What I learned about the SDK that the spec didn't cover

- `SapManagerBase.CommandTimeout` is a static int (line 5860). Setting it to a high value (the CameraFiles sample uses 1,200,000) before file ops on the camera is the right pattern — it's not a per-instance setting.
- `SapTransfer.AutoEmpty` and `Pairs[0].Cycle` are how you switch between async/sync acquisition modes (`SapXferPair.CycleMode` enum, line 4251).
- `SapAcqDevice.UpdateMode = UpdateFeatureMode.Auto` is the default and gives you live feature updates without needing manual `UpdateFeaturesFromDevice()` calls.
- `SapBuffer.MemoryType.Default = -1` (line 2783). For Xtium2 + ScatterGather use `ScatterGather = 32`. Both will work; ScatterGather is what your examples use.

## Hardware/file questions still open (need before Phase 2)

1. **CCA vs CCF vs your description.** CCA = 4K Base. CCF = 8K Full Mono with 4096 active px × 480 lines × 12-bit. You confirmed the camera is 8K — so the CCF is the source of truth. But "Mono" in the CCF vs "Color mosaic" in your prompt isn't reconciled. **If the camera sensor is a color mosaic, CamExpert's saved CCF should declare it Bayer.** Most likely interpretation: someone exported a Mono CCF and CamExpert is doing Bayer decoding downstream in the display pipeline. I need to know whether CamExpert renders the live image as monochrome or Bayer-decoded color.
2. **Does `SapAcqDevice` open on this camera?** The whole live-Gain/Offset workflow hinges on this. The fastest way to find out: load the CCF in CamExpert, expand the Feature Browser tree — if you see categories with editable Gain/Offset etc., AcqDevice is up.
3. **Sample TIFF from CamExpert.** Needed to match save format. Specifically I need to know whether it saves 12-bit packed, 16-bit MSB-aligned, etc.
4. **Screenshots** of CamExpert main view, Flat Field panel, Feature Browser — for matching the UI layout.

## Greenlight to start Phase 1?

If you confirm I can proceed, Phase 1 delivers:
- `SapCameraApp.sln` + `SapCameraApp.csproj` (WPF .NET 8 x64, references the real SapClassBasic.dll)
- `Logs/Application_yyyyMMdd.log` rolling file logger
- `SaperaHelper` with: server enumeration, resource-count probe, `LastStatusMessage` wrapper, reverse-disposal helper
- `CameraService.Connect(ccfPath)` / `Disconnect()` with try/catch + log on every Sapera step
- Minimal MainWindow with Browse CCF / Connect / Disconnect buttons, status text
- No live image yet — that's Phase 2

After Phase 1 you'd run `Connect`, watch the log fill, paste me the log if anything fails.

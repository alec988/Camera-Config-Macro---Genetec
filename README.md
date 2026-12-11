# Camera-Config-Macro---Genetec

A Security Center 5.13 macro that reads camera XML files and applies the
Genetec VMS configuration standard to each camera.

## Files

- `macro/CameraConfigMacro.cs`: the macro source. Paste it into a new Macro entity in Config Tool.
- `config/templates.xml`: target settings per template flag (from "VMS Configuration Standards - GENETEC").
- `samples/camera-template-batch-sample.xml`: sample CameraCheck export.

## Setup on the server

1. Create the macro in Config Tool and paste in `macro/CameraConfigMacro.cs`.
2. Leave the `Mode` parameter empty for normal runs (Apply). Set it to `DryRun` or `Discover` only to troubleshoot.
3. Copy `config/templates.xml` to `C:\CameraConfig\templates.xml`.
4. Put CameraCheck XML files in `C:\CameraConfig\`. The macro creates the folder if it's missing.
5. Run the macro. Logs are written to `C:\CameraConfig\Logs\`.

## Running it

Normal use: leave the `Mode` parameter empty and run the macro. It runs **Apply**:
for each camera in the XML it first checks that the camera isn't protected
(`Macro_PreserveSettings`) and that Security Center can read its stream settings, then brings it
to the standard and reads every change back. Check the log in `C:\CameraConfig\Logs\`.

Optional, for troubleshooting only (set `Mode` to one of these):

- **DryRun**: changes nothing. Logs current vs target for each setting.
- **Discover**: changes nothing. Logs each camera's streams, codecs, supported resolutions,
  network settings and WiseStream.

## What the macro applies

Only cameras listed in the XML (matched by name and unit IP) are changed. All other cameras are ignored.
A camera whose `Macro_PreserveSettings` custom field is true is never changed, even if the XML lists it.
The macro creates that boolean camera custom field (default false) the first time it runs, in any mode.

| Setting | How |
| --- | --- |
| Codec: every hardware stream to H.264, where the stream offers it and within the camera's H.264 stream limit | `Camera.SetHardwareConfiguration` |
| WiseStream = Medium (Hanwha, when supported) | `Camera.SetHardwareConfiguration` |
| ZipStream = Medium (Axis) | Only if the SDK exposes a ZipStream property |
| Stream usage: "H.264 - 1" = Recording + High resolution, "H.264 - 2" = Live + Low resolution + Remote | `Camera.SetStreamUsage` |
| Resolution: primary = highest supported, secondary = closest to 1920x1080 | `VideoStream.SetResolution` with the stream's `SupportedResolutions` |
| Frame rate, constant bit rate off, max bit rate by resolution tier, key frame interval (images) | `VideoStream.Set...` methods |
| Image quality | Property set, then read back (no Set method in the SDK) |
| Network setting: RTSP over TCP | `VideoStream.PreferredConnectionType` |
| Archiver automatic cleanup (30 days) | Logged only |

Apply mode reads every change back and logs any value Security Center didn't accept.

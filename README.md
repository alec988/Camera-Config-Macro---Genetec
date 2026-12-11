# Camera-Config-Macro---Genetec

A Security Center 5.13 macro that reads camera XML files and applies the
Genetec VMS configuration standard to each camera.

## Files

- `macro/CameraConfigMacro.cs`: the macro source. Paste it into a new Macro entity in Config Tool.
- `config/templates.xml`: target settings per template flag (from "VMS Configuration Standards - GENETEC").
- `samples/camera-template-batch-sample.xml`: sample CameraCheck export.

## Setup on the server

1. Create the macro in Config Tool and paste in `macro/CameraConfigMacro.cs`.
2. Add a string parameter `Mode` (if Config Tool doesn't pick it up from the source) and set it to `Discover`, `DryRun` or `Apply`.
3. Copy `config/templates.xml` to `C:\CameraConfig\templates.xml`.
4. Put CameraCheck XML files in `C:\CameraConfig\`. The macro creates the folder if it's missing.
5. Run the macro. Logs are written to `C:\CameraConfig\Logs\`.

## Modes

- **Discover**: changes nothing. Logs every SDK property and method on each matched camera, its streams,
  its hardware configuration and its unit (names related to resolution, codec, WiseStream, network
  and bit rate are marked `**`). Use this first to confirm what Security Center exposes.
- **DryRun** (default): changes nothing. Logs current vs target for each setting.
- **Apply**: writes the settings the macro supports, reads them back and logs changed / not accepted.

## What version 1 applies

| Setting | Status |
| --- | --- |
| Frame rate, image quality, max bit rate, key frame interval, resolution (per stream) | Applied; read back to verify |
| Codec (all streams H.264) | Applied via hardware configuration if the stream offers H.264 |
| WiseStream = Medium (Hanwha, when supported) | Applied via hardware configuration |
| ZipStream = Medium (Axis) | Applied only if the SDK exposes a ZipStream property |
| Stream usage, network setting (RTSP over TCP), constant bit rate | Logged only |
| Archiver automatic cleanup (30 days) | Logged only |

Resolution rule for now: a camera's current primary resolution is treated as its maximum,
so targets above it are capped.

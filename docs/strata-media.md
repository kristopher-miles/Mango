# Hosted Strata images and frame-sampled video

Managed Strata learns image support from the loaded runtime's `/props` field
`modalities.vision=true`. Unknown and text-only runtimes are advertised as text-only.
A first image/video request can load an otherwise eligible managed Strata profile
with unknown capabilities for authenticated discovery. Its loaded metadata must
confirm vision before inference is submitted; text-only results reject media.
Capability evidence persists across process restarts and is scoped to the prepared
configuration digest, not the model name. Configuration changes trigger discovery
again. Confirmed negative results disable further speculative media loads.
Existing image parts retain their bytes, order and provider options.

For hosted video on Windows, install standard `ffmpeg.exe` and `ffprobe.exe` in
`%LOCALAPPDATA%\Mango\media\` (GamingDesktop:
`C:\Users\Kris\AppData\Local\Mango\media\`). Alternatively set `MANGO_FFMPEG`
to an absolute ffmpeg executable path with ffprobe alongside, then restart Mango.
The executables can also reside beside Mango. PATH is not searched. Refresh the
Strata provider after installing the decoder. Video is advertised only when both
executables exist and runtime vision support was positively observed.

POST `/v1/chat/completions` with a content part
`{"type":"video_url","video_url":{"url":"data:video/mp4;base64,..."}}`.
Use the usual image-input credential scope. Remote URLs are rejected.
Only managed Strata deployments advertising video can serve this request.
Other providers reject it with HTTP 422 rather than silently discarding it.

This is frame-sampled visual understanding, not native video. Mango probes the
duration and rejects unknown durations and clips longer than 16 seconds (HTTP
422); split longer clips explicitly. It samples at 1 fps, at most 16 JPEG frames,
with approximate center-of-second timestamps, scaled within 768 by 768 pixels.
Audio is omitted; fast events between samples can be missed. Clips too short to
yield a sample are rejected. Limits: about 36 MiB encoded MP4 bytes, 48 MiB data
URL, 16 MiB decoded JPEG bytes per request, one concurrent decoder, 10 seconds
for probing and 60 seconds for decoding per clip. Existing 64 MiB request limits
also apply. Temporary files are removed after decoding. Frames replace the video
part in place, preserving surrounding text and image order. Routing accounts for
16 media items per clip conservatively. Strata validates the expanded request's
context; Mango does not override the configured served context.

Alibaba documents Text, Image and Video for Qwen4-35B-A3B:
https://help.aliyun.com/en/model-studio/qwen4-35b-a3b . The local Strata 0.1.74.4
frontend has image parsing but no native video parser; Mango supplies this bridge.

Release uses the normal signed GitHub Windows ZIP/update manifest channel.
Install the signed canary and verify both image orders and both video temporal
orders at GamingDesktop's hosted endpoint before fleet rollout. Verify product
version or `Mango-Release`, not a possibly stale installation folder name.
Do not change the provider, aliases, CPU vision, MTP or 250000 context settings.

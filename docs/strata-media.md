# Video passthrough

Mango forwards OpenAI chat `video_url` content to a destination that genuinely
advertises the `video` input modality. It preserves the URL or inline base64 video,
content order, original audio-containing bytes, `mm_processor_kwargs`, and provider
options. Mango does not fetch remote URLs, decode video, sample frames, add timestamps,
trim content, or set video duration, frame, image-token or decoded-byte budgets.
The destination owns media ingestion, supported formats and context handling.

The existing general 64 MiB request-body transport safeguard remains in this
release, including video requests. Larger uploads receive HTTP 413; an ordinary
remote video URL can be used when the provider supports fetching it. No proprietary
header is required. Removing this general safeguard safely needs a streaming chat
representation; spooling alone does not bound the existing JSON-tree parser's
allocation for a large string. This is a remaining transport limitation, not a
media duration or model context limit.

Both inline `data:video/mp4;base64,...` and ordinary HTTP(S) video URLs can be sent in
`{"type":"video_url","video_url":{"url":"..."}}` chat parts. The destination must
support the supplied source. Unsupported input modalities receive an explicit error
before provider inference, rather than silently losing the video. After cold capability discovery, authoritative loaded input mismatches return HTTP 422 on the first request as well as retries; transient resource failures retain their separate status. Video uses Mango's
existing image-input credential scope. Authentication, cancellation, queue deadlines
and normal peer routing continue to apply.

The Generic connector reads `video` from `input_modalities` or
`architecture.input_modalities` in its authenticated `/api/v1/models` inventory.
Other adapters retain the modalities reported by their provider metadata.
Managed Strata requires its authenticated `/props.modalities.video=true` to advertise
video. `modalities.vision=true` independently enables images. A model name, vision
support, an installed decoder or a large context window never implies video support.
No `video_context_fit` extension is required.

For the currently installed GamingDesktop Strata runtime, `/props` reports vision
only and `/v1/models` advertises text+image. This deployment supports images and text;
video is unavailable until the actual provider implements and advertises it.

Mango 0.0.32's `vision-evidence.json` booleans migrate as vision evidence only.
Video remains unknown, allowing cold capability discovery. Refreshed authenticated
runtime metadata supersedes cached positives or negatives independently for each
modality. New evidence lives in `media-evidence.json`, keyed by the prepared
configuration digest; configuration changes trigger discovery again. A loaded
vision-only runtime removes the former frame-bridge video advertisement.

Release through the ordinary signed GitHub fleet update channel. Qualify the signed
canary against a genuinely video-advertising fixture or host, and separately verify
that the existing Strata deployment still accepts images and rejects video. No custom
Strata implementation or provider configuration changes are part of this correction.
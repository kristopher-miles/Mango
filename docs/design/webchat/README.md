# Mango Webchat handoff

December 11, 2026. A locally built leech served the Webchat tab and routed requests to the enrolled Mango network using a temporary inference key. The catalog exposed 26 model names during qualification. The test key was revoked and the temporary node retired after verification. The installed fleet stayed on its existing release.

## A 50-message chat

[Open the scrollable transcript](long-chat.html). *The Alder Line* contains 25 two-sentence editorial requests and 25 replies drafted with `flash-next` on the enrolled Mango network. The replies were edited to exactly 500 whitespace-delimited words each. The closing prompt went to Mango with the preceding 24 exchanges.

The browser regression opens 24 saved exchanges from IndexedDB and sends the 25th prompt through the production composer. A local HTTP fixture checks all 49 request messages, then replays the closing answer as server-sent events. The test selects text in exchange 12 during generation, scrolls using a wheel and emulated touch, exercises Home, End, Page Up, Page Down and jump-to-latest, and checks every message after reload. It also switches away from a streaming conversation and back while the stream is paused.

In three desktop replays on the previous commit (`834b955`), a single send detached earlier exchange elements a median of 288 times and cleared the selection. The updated renderer appended to the active reply, detached zero earlier exchanges, and preserved both the selection and its reading position. The median main-thread time from send through completion went from 196.5 ms to 51.3 ms.

| Edge viewport | Transcript height | Visible transcript | 95th-percentile frame interval while scrolling | Restore from IndexedDB and paint |
| --- | ---: | ---: | ---: | ---: |
| Desktop, 1440 × 900 | 22,076 px | 748 px | 16.8 ms | 58 ms |
| Phone emulation, 390 × 844 | 39,128 px | 724 px | 16.8 ms | 67 ms |

Timings are medians of three headless Edge runs on this Windows machine using the standalone Webchat layout. Each scrolling sample traversed the full transcript over 90 animation frames. A separate run at 4× emulated CPU slowdown recorded 95th-percentile frame intervals of 16.8 ms on both viewports. The throttled phone run recorded one 50 ms main-thread task during generation and navigation.

The locally built Mango dashboard also passed at 1440 × 900, 390 × 844, 844 × 390 and 320 × 568. Each had one transcript scrollbar, a visible composer and zero horizontal overflow. Compared with the previous commit, the compact chat composer and mobile spacing increased the phone tab’s reading area from 468 to 578 pixels. Landscape increased from 123 to 208 pixels. [Desktop screenshot](long-tab-desktop.png) · [Phone screenshot](long-tab-mobile.png) · [Landscape screenshot](long-tab-landscape.png)

Run `python tests/webui/webchat-long.py` from the checkout with Python Playwright and Edge installed. Add `--cpu-rate 4` to repeat the throttled run. The regression uses a disposable browser context and a loopback replay server.

## Live endpoint results

| Surface | Model and endpoint | Browser evidence |
| --- | --- | --- |
| Chat | `flash-next` · `/v1/chat/completions` | Streamed a two-sentence summary using an attached orchard survey. The attachment and conversation survived reload. |
| Image | `sdxs-512-dreamshaper` · `/v1/images/generations` | Returned two decodable 512×512 images in one request. Both had download controls. This deployment rejected a separate negative-prompt request. The successful batch used its default sampling settings. |
| Audio | `kokoro-82m` · `/v1/audio/speech` | Returned a 4.875-second WAV in the selected voice. The browser decoded it and advanced playback. |
| Decision | `fastino_glide-9b` · `/v1/systemone` | Evaluated two named questions in one request. The browser displayed an 85.4% probability and the selected aroma with its distribution. A separate request verified the score response. |
| Embedding | `pplx-embed-v1-0.6b` · `/v1/embeddings` | Displayed a 1,024-dimensional vector. |

### Chat with a file

![Streamed orchard summary with attached field notes](chat.png)

### Image generation

![Two generated botanical illustrations and the image controls](image.png)

### Audio generation

![Kokoro speech result in the browser player](audio.png)

### System One decisions

![Probability, choice and distribution from the live decision endpoint](decision.png)

### Embeddings

![Expandable vector returned by the embedding endpoint](embedding.png)

## Hosting and browser behavior

Webchat is opt-in on each node. The Webchat listener served the application while the node's contribution role was Leech. Separate transport checks bound HTTP and HTTPS to a private network interface on this machine. The HTTPS check verified the certificate against the selected IP. A bad certificate change restored the previous listener, and disabling hosting closed it. Requests to administration paths on the Webchat port returned 404. Inference required its own key, including when the caller supplied a local console token.

![Webchat tab and node hosting controls](hosting.png)

The browser starts with an empty credential field. The model list respects the entered key. The small activity graph polls every 30 seconds while visible. Its tooltip identifies the rate as a recent generation speed or, on older peers, average output throughput over ten minutes.

![Initial API key dialog](key.png)

Reload checks covered the saved key, session rail, prompt, settings and attached file. Inspection of the five stored turns found results for chat, decisions and embeddings. The image and speech turns contained their inputs and completion status. Both could refill the composer after reload. The media clock glyph explains output retention on hover.

![Saved conversation restored at 390 pixels wide](mobile.png)

## Provider coverage

The live catalog had no transcription model. A browser fixture verified a multipart WAV upload and rendered the returned text. A separate fixture advertised two reasoning levels and verified the selected value in the chat request. Provider tests cover native capability discovery and the intersection of supported levels for a pooled model.

![Transcription upload verified with a labeled local fixture](transcription-fixture.png)

## Design and verification

The first prototype used Mango's existing palette, glyphs and type scale, with a saved-session rail and separate composers. Hugging Face Chat UI, licensed under Apache-2.0, provided a reference for navigation. The implementation uses Mango's own assets and browser APIs. [Interactive prototype](../webchat-prototype.html) · [Prototype screenshot](../webchat-prototype.png) · [Upstream reference](https://github.com/huggingface/chat-ui)

The Windows and portable Release builds passed. All 38 WebUI tests passed. The Mango host suite completed once during development. Repeat runs reached the existing shared-alias assertion about recovering the fastest worker from stale native occupancy. The same isolated check failed on the starting commit, `e350603`. Webchat listener, authorization and provider metadata checks passed on the candidate. The browser checks ran in Edge against the local Webchat listener. [Usage guide](../../usage.md#webchat) · [Headless hosting](../../admin-cli.md#webchat-hosting)

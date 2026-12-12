# Mango Webchat handoff

December 11, 2026. The screenshots show the revised Webchat. Layout checks ran in a locally built Mango dashboard. For inference checks, Edge loaded the candidate's static files on the installed Mango node's origin and sent the browser's API requests to the enrolled network. The temporary inference keys were revoked after testing.

## Layout and interaction

The first visible item in an open thread is the conversation. A right-aligned bubble identifies the user's message. The assistant's reply uses the reading column directly. The thread title and its actions live in the sidebar. **New thread** opens the six response types. Image, audio and decision controls open for a new thread and fold after submission. [Layout prototype](composer-prototype.png) · [New thread](new-thread.png) · [Desktop dashboard](long-tab-desktop.png) · [Phone dashboard](long-tab-mobile.png)

- **Starting and finding threads.** ChatGPT's web sidebar groups recent conversations and keeps settings at its foot. Claude's sidebar puts New chat above recent work and gives individual items a menu. Mango uses the rail for creation, history, rename and delete. On a phone it opens from the composer and dismisses with a selection, a tap outside or Escape. [ChatGPT web sidebar](https://help.openai.com/en/articles/6825453-chatgpt-release-notes) · [Claude sidebar](https://support.claude.com/en/articles/18694317-get-started-with-the-new-look-in-claude)
- **Composing a request.** Claude places model selection and attachments beside the input. Mango keeps both there at desktop and phone widths, and shows effort when the selected model supports it. The 50-message browser test selects an advertised effort, inspects the outgoing request and restores the selection after reload. [Claude chat interface](https://support.claude.com/en/articles/8114491-get-started-with-claude)
- **Reading and inspecting a reply.** The Mango dashboard retains one navigation bar. Thread creation and hosting do not occupy the reading column. Each response has its own model and elapsed request time. A text response uses provider-reported tokens and speed when available. The hover text identifies the fallback average over total request time. Older saved responses show only recorded information. [Live chat with response measurements](chat.png)

| Dashboard viewport | Previous reading height | Revised reading height | Recovered |
| --- | ---: | ---: | ---: |
| Desktop, 1440 × 900 | 621 px | 751 px | 130 px |
| Phone, 390 × 844 | 578 px | 710 px | 132 px |
| Landscape, 844 × 390 | 208 px | 299 px | 91 px |
| Small phone, 320 × 568 | 319 px | 436 px | 117 px |

Each measurement is the scrollable transcript's client height with the single-line composer visible. All four dashboard sizes had one transcript scrollbar, zero horizontal overflow and zero outer-page scroll. Phone and landscape checks used Edge viewport and touch emulation. [Landscape dashboard](long-tab-landscape.png)

## A 50-message chat

[Open the scrollable transcript](long-chat.html). *The Alder Line* contains 25 two-sentence editorial requests and 25 replies drafted with `flash-next` on the enrolled Mango network. The replies were edited to exactly 500 whitespace-delimited words each. The closing prompt went to Mango with the preceding 24 exchanges.

The browser regression opens 24 saved exchanges from IndexedDB and sends the 25th prompt through the production composer. A local HTTP fixture checks all 49 request messages, then replays the closing answer as server-sent events. The test selects text in exchange 12 during generation, scrolls using a wheel and emulated touch, exercises Home, End, Page Up, Page Down and jump-to-latest, and checks every message after reload. It also switches away from a streaming conversation and back while the stream is paused.

In three desktop replays of this revision, streaming the last response detached zero earlier exchanges. Selected text stayed selected and the reading position moved zero pixels.

| Edge viewport | Transcript height | Visible transcript | 95th-percentile frame interval while scrolling | Restore from IndexedDB and paint |
| --- | ---: | ---: | ---: | ---: |
| Desktop, 1440 × 900 | 22,463 px | 802 px | 16.8 ms | 57 ms |
| Phone emulation, 390 × 844 | 43,408 px | 753 px | 16.8 ms | 55 ms |

Timings are medians of three consecutive headless Edge runs on this Windows machine using standalone Webchat. Each scrolling sample traversed the full transcript over 90 animation frames. A 4× CPU-slowdown run also measured a 16.8 ms 95th-percentile frame interval on both viewports. The throttled phone recorded two main-thread tasks of 55 and 56 ms during the wider generation and navigation test. During an earlier run concurrent with builds, other browser tests and live inference, the phone's 95th-percentile frame interval reached 116.7 ms.

Run `python tests/webui/webchat-long.py` from the checkout with Python Playwright and Edge installed. Add `--cpu-rate 4` to repeat the throttled run. The regression uses a disposable browser context and a loopback replay server.

## Live endpoint results

| Surface | Model and endpoint | Browser evidence |
| --- | --- | --- |
| Chat | `flash-next` · `/v1/chat/completions` | Streamed a two-sentence summary using an attached orchard survey. The reply footer showed 27.7 seconds, 137 output tokens and 120.8 tok/s. The attachment, conversation and measurements survived reload. |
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

The browser starts with an empty credential field. The model list respects the entered key. The sidebar graph polls every 30 seconds while visible. It shows queue depth when available and uses observed serving-slot availability on older networks. Hover text labels the measurement and adds network throughput when reported.

![Initial API key dialog](key.png)

Reload checks covered the saved key, session rail, prompt, settings and attached file. Inspection of the five stored turns found results for chat, decisions and embeddings. The image and speech turns contained their inputs and completion status. Both could refill the composer after reload. The media clock glyph explains output retention on hover.

![Saved conversation restored at 390 pixels wide](mobile.png)

## Provider coverage

The live catalog had no transcription model. A browser fixture verified a multipart WAV upload and rendered the returned text. A separate fixture advertised two reasoning levels and verified the selected value in the chat request. Provider tests cover native capability discovery and the intersection of supported levels for a pooled model.

![Transcription upload verified with a labeled local fixture](transcription-fixture.png)

## Design and verification

The first prototype used Mango's existing palette, glyphs and type scale, with a saved-session rail and separate composers. Hugging Face Chat UI, licensed under Apache-2.0, provided a reference for navigation. The implementation uses Mango's own assets and browser APIs. [Interactive prototype](../webchat-prototype.html) · [Prototype screenshot](../webchat-prototype.png) · [Upstream reference](https://github.com/huggingface/chat-ui)

The Windows and portable Release builds and all 39 WebUI unit tests passed for this layout pass. During the original feature build, the Mango host suite completed once. Repeat runs reached the existing shared-alias assertion about recovering the fastest worker from stale native occupancy. The same isolated check failed on the starting commit, `e350603`. Webchat listener, authorization and provider metadata checks passed during that qualification. [Usage guide](../../usage.md#webchat) · [Headless hosting](../../admin-cli.md#webchat-hosting)

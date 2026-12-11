# Mango Webchat handoff

December 11, 2026. A locally built leech served the Webchat tab and routed requests to the enrolled Mango network using a temporary inference key. The catalog exposed 26 model names during qualification. The test key was revoked and the temporary node retired after verification. The installed fleet stayed on its existing release.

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

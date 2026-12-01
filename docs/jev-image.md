# Jev image classification

**Jev (image)** (`jev-image`) is an opt-in Live workflow classifier. Select a separate page reader, such as Tesseract, to obtain page text for identifiers and extraction. Jev (image) classifies the page pixels; it does not replace the reader or change the reader's text. Existing `jev` workflows continue to use text classification. The Simulation defaults are unchanged.

Configure `paprika__JevImageModel` as `jev-1.14.0` or `jev-1.13.0`, and supply `paprika__JevApiKey` through the server's approved credential mechanism. Save a Live workflow version with the `jev-image` classifier, the configured image model, and an explicit reader. Versioned model IDs are required for image classification so a moving alias can't silently change a published workflow. Changing the configured image model makes older bindings unavailable until that model is restored or a new workflow version is selected.

## TypeSafe System One contract

The classifier uses HTTPS `POST https://api.typesafe.ai/v1/systemone` with bearer authentication. Each image request sets `TypeSafe-Danger-Zone-Images: true`. The JSON `state.currentPageImage` references a UUID-keyed `assets` entry containing `type: "image"`, `format: "png"` and `data_base64` without a data URI prefix.

Paprika renders one source page per request. It scales down oversized pages and pads narrow pages to fit TypeSafe's bounds of 280 to 1568 pixels per side, with a 12 MiB encoded PNG limit in Paprika. Use upright originals. For pages after the first, the classifier can use a bounded prefix of the previous page's reader text from the same source to assess continuation.

The `documentType` Choice is limited to types in the published release, including `unknown` when no type fits. The `startsDocument` Noul evaluates the boundary. Paprika checks the returned model, allowed choices and response shape before accepting a prediction; the first page of each source starts a new document. Local evidence records the model, page identity, raster digest and usage, without saving the image request or raw provider response.

TypeSafe exposes Choice, Noul, Score and Box answers. It has no transcription response for arbitrary text. A Choice among known identifier candidates can select an exact printed value with leading zeros, but it can't extract an identifier that was never offered. Paprika continues to use the selected reader for shipment identifiers and other fields. TypeSafe currently describes image input as an early preview.

See [System One](https://docs.typesafe.ai/api/system-one.md), [Images](https://docs.typesafe.ai/images.md) and [Models](https://docs.typesafe.ai/models.md).

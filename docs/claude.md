# Use Claude in a Live workflow

In the workflow editor, select **Live** and choose the **Page reader** and **Classifier** separately. Set either stage to **Claude**, or set both explicitly. Publish and select the workflow version. For example, you can use Tesseract to read pages locally and send only the text to Claude to classify them. You can also use Claude to read pages and run local keyword rules on the returned text.

| Stage | Data sent to Anthropic |
| --- | --- |
| Claude page reader | One JPEG image per page. Paprika renders PDF pages locally before sending them; it sends neither the whole PDF nor an attachment URL. |
| Claude classifier, separate request | The current page's text, the preceding page's text when it belongs to the same source, and the published workflow's allowed types and classification guidance. It sends no images. |
| Claude reader and classifier, combined request | One JPEG of the current page, preceding text from the same source if available, and the published workflow's allowed types and classification guidance. Claude uses the image and its transcription to propose the type and boundary. |

Set `ANTHROPIC_API_KEY` (or `paprika__Anthropic__ApiKey`) in the API server's environment from your secret store. To use separate keys, set `paprika__Anthropic__ReaderApiKey` or `paprika__Anthropic__ClassifierApiKey` for the corresponding stage. `paprika__Anthropic__ReaderModel` and `paprika__Anthropic__ClassifierModel` select the approved model for each stage. Both default to `claude-haiku-4-5-20251001`; `claude-sonnet-4-6` and `claude-opus-4-6` are also supported. Only selected stages require credentials. Other separately enabled features, such as AI field extraction, have their own configuration.

Publishing pins the provider and model for each selected stage. When both stages explicitly use Claude with the same pinned model and the same configured Anthropic credential, Paprika combines them into one request per fresh page. Different models or separately scoped credentials use separate requests. To change the model or provider, publish a new workflow version.

A retry resumes from the packet's completed stages. If an existing page already has a saved transcription but no classification, Claude gets only the text needed to finish classification. An unavailable or invalid response fails the selected stage without switching providers. Ordinary Simulation, Simulation with Tesseract, and offline comparison do not send data to Anthropic.

The reader transcribes visible text, including leading zeros. Claude can misread scans, so check important values against the original. The classifier proposes a type and page boundary using the released taxonomy and leaves ambiguous types as **Unknown** for review. Shipment verification, field extraction and approval for export each follow the workflow's separate rules.

See Anthropic's [vision](https://platform.claude.com/docs/en/build-with-claude/vision) and [API data retention](https://platform.claude.com/docs/en/manage-claude/api-and-data-retention) documentation when deciding which documents may be sent.

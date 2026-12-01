# Use Google Document AI in a Live workflow

Google Document AI is a separate classifier choice from Gemini. Select **Live**, choose a **Page reader**, then choose **Google Document AI** as the **Classifier**. Select the displayed processor type and version, save the draft, publish it, and select that workflow version for intake. The page reader still supplies text for the rest of the workflow.

| Processor choice | When to use it | What Paprika sends |
| --- | --- | --- |
| **Custom Classifier** | A file expected to contain one document. A single page can get a type suggestion. For a multi-page source, a whole-file type suggestion is shown for review; it doesn't establish boundaries or label individual pages. | One normalized PDF, PNG or JPEG per source. |
| **Custom Splitter** | A combined PDF that can contain multiple documents. Google suggests the type and page range of each document. | One whole normalized PDF per source. Direct PNG and JPEG sources stay in review without being sent to Document AI. |

For both choices, Paprika sends the source bytes to the processor's regional API. ZIPs and Office files go through normal intake first; Paprika sends eligible normalized members or PDF renderings and retains the original attachments and page lineage. Sources over 15 pages, 40 MB, or 40 megapixels for images stay in review without being sent. Paprika doesn't split an oversized source into smaller requests.

Configure one or both of these settings on the **API server** using existing deployed [processor version resource names](https://docs.cloud.google.com/document-ai/docs/manage-processor-versions#select_a_processor_version):

```text
paprika__GoogleDocumentAi__ClassifierProcessorVersion=projects/<project>/locations/<region>/processors/<classifier-id>/processorVersions/<classifier-version-id>
paprika__GoogleDocumentAi__SplitterProcessorVersion=projects/<project>/locations/<region>/processors/<splitter-id>/processorVersions/<splitter-version-id>
```

Use the exact **Version ID** from Google Cloud. Channel aliases like `stable` and `rc` are unsuitable for a pinned workflow. Check that the version supports the intended region, processor function and data location. Configure the server identity through [Application Default Credentials](https://docs.cloud.google.com/docs/authentication/provide-credentials-adc), preferably an attached or federated workload identity. The versioned [online process method](https://docs.cloud.google.com/document-ai/docs/reference/rest/v1/projects.locations.processors.processorVersions/process) requires the `cloud-platform` OAuth scope and `documentai.processorVersions.processOnline` on the resource. If local ADC uses a separate quota project, that identity also needs permission to use the quota project. Keep credentials on the server. The workflow editor checks the configured choices without contacting Google or looking up credentials.

Use processor labels that match the published taxonomy's type IDs, such as `bol`, `pod` or `packing_list`. Paprika allows case and dash/underscore differences only when they identify a single type. A classifier suggestion needs a score of at least 0.50 and a lead of at least 0.10 over the next class. Split ranges need a score of at least 0.50 and must cover the entire source in order without overlap or gaps. Missing or ambiguous evidence stays **Unknown** or is flagged for review. An explicit workflow split rule can produce different groups; review calls out the conflict. Google suggestions require human review and do not verify shipments, identities or field values.

Publishing pins the exact processor version. Removing a pin from server configuration blocks new processing with that workflow version; existing review and approved records remain available. To switch processors or versions, select the new binding in a new workflow version and publish it. A transfer failure uses the packet's normal retry behavior and resumes from saved source results, without switching processors. Simulation never uses Document AI.

Google references: [Custom Classifier and Custom Splitter](https://docs.cloud.google.com/document-ai/docs/processors-list#classify_documents), [splitter response and page anchors](https://docs.cloud.google.com/document-ai/docs/splitters), [file types](https://docs.cloud.google.com/document-ai/docs/file-types), and [processor limits](https://docs.cloud.google.com/document-ai/limits#classification_processors).

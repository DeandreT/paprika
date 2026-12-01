import { Injectable, computed, inject, signal } from "@angular/core";
import { HttpClient, HttpErrorResponse } from "@angular/common/http";
import { firstValueFrom } from "rxjs";
import { CatalogEntry, ClassifierId, ClassifierProvider, GenerativeProviderId, LegacyClassifierId, PageReaderId, PageReaderInfo, StagePickerProviderId, VersionRef, WorkflowCatalog, WorkflowConfig, SplitPolicy } from "./models";

export const splitPolicy = (mode: SplitPolicy["mode"] = "classifier"): SplitPolicy => ({ mode, pageCount: 1, pattern: "" });
export const refKey = (ref: VersionRef | null | undefined) => ref ? `${ref.id}@${ref.version}` : "";
export const classifierNames: Record<ClassifierId, string> = { jev: "Jev", openai: "OpenAI Decisions", custom: "Self-hosted classifier", claude: "Claude", gemini: "Google Gemini", "google-document-ai": "Google Document AI", local: "Local keyword rules", "jev-image": "Jev (page image)" };
export const pageReaderNames: Record<PageReaderId, string> = { tesseract: "Tesseract (English, local)", azure: "Azure Document Intelligence", openai: "OpenAI vision", claude: "Claude vision", gemini: "Google Gemini vision" };
type Binding = Pick<WorkflowConfig, "providerProfile" | "model" | "mode">;
type BindingProjection = Pick<CatalogEntry, "resolvedClassifierProvider" | "classifierBindingUnavailable" | "status">;
const isLegacyClassifierId = (id: unknown): id is LegacyClassifierId => id === "jev" || id === "openai";
export const hasReaderPicker = (id: unknown): id is GenerativeProviderId =>
  id === "claude" || id === "openai" || id === "gemini";
export const hasStagePicker = (id: unknown): id is StagePickerProviderId =>
  hasReaderPicker(id) || id === "google-document-ai";
const isClassifierId = (id: unknown): id is ClassifierId =>
  hasStagePicker(id) || id === "jev" || id === "custom" || id === "local" || id === "jev-image";
const isPageReaderId = (id: unknown): id is PageReaderId =>
  hasReaderPicker(id) || id === "tesseract" || id === "azure";

function modelSelection(provider: PageReaderInfo | ClassifierProvider | undefined, pin: string | null | undefined, useDefault: boolean, blocked = false) {
  const defaultModel = provider?.model || "";
  const models = provider?.models ?? [];
  const model = pin ?? (useDefault && models.includes(defaultModel) ? defaultModel : "");
  const allowed = models.includes(model) && !!model;
  const modelLabels = provider && "modelLabels" in provider ? provider.modelLabels : undefined;
  return { defaultModel, models, model, modelLabels, allowed, available: allowed && !blocked };
}

export function pageReaderInfo(workflow: WorkflowConfig, readers: PageReaderInfo[], automaticReady: boolean, entry: Pick<CatalogEntry, "status" | "pageReaderBindingUnavailable">) {
  if (!workflow.pageReader) return workflow.mode === "simulation"
    ? { ready: true, text: "Local PDF text. Scanned pages and images go to review." }
    : { ready: automaticReady, text: automaticReady ? "OCR configured (automatic)" : "OCR provider needs configuration." };
  const reader = readers.find(candidate => candidate.id === workflow.pageReader);
  const name = pageReaderNames[workflow.pageReader];
  if (hasReaderPicker(workflow.pageReader)) {
    const picker = modelSelection(reader, workflow.pageReaderModel, entry.status === "draft", entry.pageReaderBindingUnavailable);
    const { model, allowed, available } = picker;
    const label = model ? `${name} · ${model}` : name;
    const status = !available ? (allowed ? "Pinned endpoint unavailable" : model ? "Pinned model unavailable" : "Choose an approved reader model")
      : reader?.configured ? "" : "Not configured";
    return { id: workflow.pageReader, name, provider: reader, ready: !status, picker, text: status ? `${label} · ${status}` : label };
  }
  if (!reader?.configured) return { ready: false, text: reader?.reason || `${name} needs server configuration.` };
  if ((reader.model || undefined) !== workflow.pageReaderModel)
    return { ready: false, text: `${name}: pinned reader model unavailable.` };
  return { ready: true, text: `${name}${reader.model ? " · " + reader.model : ""}` };
}

export function classifierInfo(workflow: Binding, providers: ClassifierProvider[], projection: BindingProjection) {
  // The server resolves legacy models; a self-hosted classifier always needs an explicit pin.
  const profile = workflow.providerProfile;
  const resolvedLegacy = projection.resolvedClassifierProvider;
  const id = isClassifierId(profile) ? profile
    : (profile === "default" || profile == null) && isLegacyClassifierId(resolvedLegacy) ? resolvedLegacy : undefined;
  const provider = providers.find(p => p.id === id);
  const isProcessor = id === "google-document-ai";
  const picker = hasStagePicker(id)
    ? modelSelection(provider, workflow.model, projection.status === "draft" && profile === id && !isProcessor, projection.classifierBindingUnavailable)
    : undefined;
  const model = picker?.model ?? workflow.model;
  const modelMatches = picker?.allowed ?? (!!provider && provider.model === model && !!model);
  const bindingUnavailable = (id === "custom" || !!picker) && projection.classifierBindingUnavailable === true;
  const ready = modelMatches && provider?.configured === true && !bindingUnavailable;
  const name = id ? classifierNames[id] : "Unresolved classifier";
  const modelLabel = model && (picker?.modelLabels?.[model] ?? model);
  const status = !model ? picker ? `Choose an approved ${name} ${isProcessor ? "processor" : "classifier model"}.` : "Choose a classifier to pin its model."
    : !id ? `${name} · ${model}. This model needs an explicit provider.`
    : `${name} · ${modelLabel} · ${!modelMatches ? `Pinned ${isProcessor ? "processor" : "model"} unavailable` : bindingUnavailable ? "Pinned endpoint unavailable" : ready ? "Configured" : "Not configured"}`;
  return { id, name, isProcessor, provider, picker, modelMatches, bindingUnavailable, ready, status };
}
export const apiError = (error: unknown, fallback: string) => {
  const body = error instanceof HttpErrorResponse ? error.error : null;
  return body && typeof body.error === "string" ? `${fallback} ${body.error.slice(0, 1000)}` : fallback;
};
export function normalizeEntry(entry: CatalogEntry): CatalogEntry {
  const value = structuredClone(entry);
  value.description ??= "";
  if (value.kind === "type") value.documentType = {
    keywords: Array.isArray(value.documentType?.keywords) ? value.documentType.keywords : [],
    instructions: value.documentType?.instructions ?? "",
    split: { ...splitPolicy("inherit"), ...value.documentType?.split },
  };
  if (value.kind === "release") value.release = { types: Array.isArray(value.release?.types) ? value.release.types.filter(Boolean) : [] };
  if (value.kind === "workflow") value.workflow = {
    release: value.workflow?.release ?? { id: "", version: 1 },
    mode: value.workflow?.mode ?? "simulation",
    providerProfile: value.workflow ? value.workflow.providerProfile : "default",
    model: value.workflow?.model,
    ...(value.workflow?.pageReader ? { pageReader: value.workflow.pageReader } : {}),
    ...(value.workflow?.pageReaderModel != null ? { pageReaderModel: value.workflow.pageReaderModel } : {}),
    instructions: value.workflow?.instructions ?? "",
    defaultSplit: { ...splitPolicy(), ...value.workflow?.defaultSplit },
    identifierKinds: Array.isArray(value.workflow?.identifierKinds) ? value.workflow.identifierKinds : [],
    requiredIdentifierKinds: Array.isArray(value.workflow?.requiredIdentifierKinds) ? value.workflow.requiredIdentifierKinds : [],
    ...(value.workflow?.capabilities ? { capabilities: value.workflow.capabilities } : {}),
  };
  return value;
}
@Injectable({ providedIn: "root" })
export class WorkflowStore {
  private http = inject(HttpClient);
  private readonly empty: WorkflowCatalog = { entries: [], defaultWorkflow: null, policies: [], providerProfiles: [], classifierProviders: [], pageReaders: [], stats: [], liveModel: "", canUpload: false };
  catalog = signal(this.empty);
  clear() { this.catalog.set(this.empty); }
  loading = signal(false);
  error = signal("");
  published = computed(() => this.catalog().entries.filter(e => e.kind === "workflow" && e.status === "published"));
  defaultEntry = computed(() => this.published().find(e => refKey(e) === refKey(this.catalog().defaultWorkflow)));
  async load() {
    this.loading.set(true);
    this.error.set("");
    try {
      const result = await firstValueFrom(this.http.get<WorkflowCatalog>("/api/workflows"));
      this.catalog.set({
        canUpload: result?.canUpload === true,
        liveModel: result?.liveModel ?? "",
        entries: Array.isArray(result?.entries) ? result.entries.filter(Boolean).map(normalizeEntry) : [],
        defaultWorkflow: result?.defaultWorkflow ?? null,
        policies: Array.isArray(result?.policies) ? result.policies : [],
        providerProfiles: Array.isArray(result?.providerProfiles) ? result.providerProfiles : [],
        classifierProviders: Array.isArray(result?.classifierProviders) ? result.classifierProviders.filter(p => p && isClassifierId(p.id)) : [],
        pageReaders: Array.isArray(result?.pageReaders) ? result.pageReaders.filter(p => p && isPageReaderId(p.id)) : [],
        stats: Array.isArray(result?.stats) ? result.stats.filter(Boolean) : [],
      });
    } catch (error) { this.clear(); this.error.set(apiError(error, "Could not load workflows. Retry catalog loading.")); }
    finally { this.loading.set(false); }
  }
}

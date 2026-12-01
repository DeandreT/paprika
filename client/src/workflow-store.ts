import { Injectable, computed, inject, signal } from "@angular/core";
import { HttpClient, HttpErrorResponse } from "@angular/common/http";
import { firstValueFrom } from "rxjs";
import { CatalogEntry, ClassifierId, ClassifierProvider, LegacyClassifierId, PageReaderId, PageReaderInfo, VersionRef, WorkflowCatalog, WorkflowConfig, SplitPolicy } from "./models";

export const splitPolicy = (mode: SplitPolicy["mode"] = "classifier"): SplitPolicy => ({ mode, pageCount: 1, pattern: "" });
export const refKey = (ref: VersionRef | null | undefined) => ref ? `${ref.id}@${ref.version}` : "";
export const classifierNames: Record<ClassifierId, string> = { jev: "Jev", openai: "OpenAI Decisions", custom: "Self-hosted classifier", claude: "Claude", local: "Local keyword rules", "jev-image": "Jev (page image)" };
export const pageReaderNames: Record<PageReaderId, string> = { tesseract: "Tesseract (English, local)", azure: "Azure Document Intelligence", openai: "OpenAI vision", claude: "Claude vision" };
type Binding = Pick<WorkflowConfig, "providerProfile" | "model" | "mode">;
type BindingProjection = Pick<CatalogEntry, "resolvedClassifierProvider" | "classifierBindingUnavailable" | "status">;
const isLegacyClassifierId = (id: unknown): id is LegacyClassifierId => id === "jev" || id === "openai";
const isClassifierId = (id: unknown): id is ClassifierId =>
  isLegacyClassifierId(id) || id === "custom" || id === "claude" || id === "local" || id === "jev-image";
const isPageReaderId = (id: unknown): id is PageReaderId =>
  id === "tesseract" || id === "azure" || id === "openai" || id === "claude";

function claudeModelSelection(provider: PageReaderInfo | ClassifierProvider | undefined, pin: string | undefined, draft: boolean, blocked = false) {
  const defaultModel = provider?.model || "";
  const models = provider?.models ?? [];
  const model = pin || (draft && models.includes(defaultModel) ? defaultModel : "");
  return { defaultModel, models, model, providerAvailable: !!provider, available: !blocked && models.includes(model) };
}

export function pageReaderInfo(workflow: WorkflowConfig, readers: PageReaderInfo[], automaticReady: boolean, entry: Pick<CatalogEntry, "status" | "pageReaderBindingUnavailable">) {
  if (!workflow.pageReader) return workflow.mode === "simulation"
    ? { ready: true, text: "Local PDF text. Scanned pages and images go to review." }
    : { ready: automaticReady, text: automaticReady ? "OCR configured (automatic)" : "OCR provider needs configuration." };
  const reader = readers.find(candidate => candidate.id === workflow.pageReader);
  const name = pageReaderNames[workflow.pageReader];
  if (workflow.pageReader === "claude") {
    const claudeModel = claudeModelSelection(reader, workflow.pageReaderModel, entry.status === "draft", entry.pageReaderBindingUnavailable);
    const { model, available } = claudeModel;
    const label = model ? `${name} · ${model}` : name;
    if (!available) return { ready: false, claudeModel, text: `${label} · ${model ? "Pinned model unavailable" : "Choose an approved reader model"}` };
    if (!reader?.configured) return { ready: false, claudeModel, text: `${label} · Not configured` };
    return { ready: true, claudeModel, text: label };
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
  const claudeModel = id === "claude"
    ? claudeModelSelection(provider, workflow.model, projection.status === "draft", projection.classifierBindingUnavailable)
    : undefined;
  const model = claudeModel?.model ?? workflow.model;
  const modelMatches = claudeModel?.available ?? (!!provider && provider.model === model && !!model);
  const bindingUnavailable = id === "custom" && projection.classifierBindingUnavailable === true;
  const ready = modelMatches && provider?.configured === true && !bindingUnavailable;
  const name = id ? classifierNames[id] : "Unresolved classifier";
  const status = !model ? claudeModel ? "Choose an approved Claude classifier model." : "Choose a classifier to pin its model."
    : !id ? `${name} · ${model}. This model needs an explicit provider.`
    : `${name} · ${model} · ${!modelMatches ? "Pinned model unavailable" : bindingUnavailable ? "Pinned endpoint unavailable" : ready ? "Configured" : "Not configured"}`;
  return { id, name, provider, claudeModel, modelMatches, bindingUnavailable, ready, status };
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
    providerProfile: value.workflow?.providerProfile ?? "default",
    model: value.workflow?.model ?? "",
    ...(value.workflow?.pageReader ? { pageReader: value.workflow.pageReader } : {}),
    ...(value.workflow?.pageReaderModel ? { pageReaderModel: value.workflow.pageReaderModel } : {}),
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

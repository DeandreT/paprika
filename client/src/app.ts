import { Component, DestroyRef, ElementRef, computed, inject, linkedSignal, signal, viewChild } from "@angular/core";
import {
  HttpClient,
  HttpErrorResponse,
  HttpHeaders,
} from "@angular/common/http";
import { FormsModule } from "@angular/forms";
import { DatePipe, PercentPipe } from "@angular/common";
import { MatButtonModule } from "@angular/material/button";
import { MatProgressBarModule } from "@angular/material/progress-bar";
import { MatMenuModule } from "@angular/material/menu";
import { CdkDragDrop, DragDropModule } from "@angular/cdk/drag-drop";
import { firstValueFrom } from "rxjs";
import { Config, Packet, Document, IntakeError, Page, PacketRevision, VersionRef } from "./models";
import { PagePreviewComponent } from "./pdf-preview";
import { signalPreviewIntent, cancelPreviewIntent } from "./preview-backend";
import { DeliveryComponent } from "./delivery";
import { OperationsComponent } from "./operations";
import { WorkflowStore, classifierInfo, pageReaderInfo, pageReaderNames, refKey, splitPolicy } from "./workflow-store";
import { WorkflowManagerComponent } from "./workflow-manager";
import { QualityPanelComponent } from "./quality-panel";
import { ReferencePanelComponent, type ReferenceResult } from "./reference-panel";
import { ClarificationPanelComponent, type ClarificationChange } from "./reference-panel.clarification";
import { ClaimUnavailable, GuidedReferences } from "./guided-references";
import { OperationsPanelComponent } from "./operations-panel";
import { readReviewLink } from "./reviewer-link";
import { ExtractionPanelComponent } from "./extraction-panel";
import { PacketFieldsComponent } from "./packet-fields";
import { CasePanelComponent } from "./case-flows/case-panel";
import { FlowPanelComponent } from "./case-flows/flow-panel";
import { ThemeService } from "./theme";
import { ClassificationWizardComponent } from "./classification-wizard";

@Component({
  selector: "app-root",
  standalone: true,
  imports: [
    FormsModule,
    DatePipe,
    PercentPipe,
    MatButtonModule,
    MatProgressBarModule,
    MatMenuModule,
    DragDropModule,
    PagePreviewComponent,
    DeliveryComponent,
    OperationsComponent,
    WorkflowManagerComponent,
    QualityPanelComponent,
    ReferencePanelComponent,
    ClarificationPanelComponent,
    OperationsPanelComponent,
    ExtractionPanelComponent,
    PacketFieldsComponent,
    CasePanelComponent,
    FlowPanelComponent,
    ClassificationWizardComponent,
  ],
  templateUrl: "./app.html",
})
export class AppComponent {
  previewIntent = signalPreviewIntent;
  cancelPreviewIntent = cancelPreviewIntent;
  theme = inject(ThemeService);
  classificationAdvanced = signal(false);
  classificationStage = signal<"upload" | "review" | "approve" | "export">("upload");
  private uploadInput = viewChild<ElementRef<HTMLInputElement>>("filePicker");
  chooseUpload() { this.uploadInput()?.nativeElement.click(); }
  originalAttachment(page: Page) {
    return this.packet()?.attachments?.find(a => a.id === page.origin?.source.attachmentId);
  }
  sourceDescription(page: Page) {
    const origin = page.origin;
    if (!origin) return `${page.sourceName} · Source page ${page.pageNumber}`;
    const source = origin.source;
    const parts = [`File ${source.attachmentOccurrence}: ${source.attachmentName}`];
    if (source.archiveMember) parts.push(`Entry ${source.archiveMember.occurrence}: ${source.archiveMember.path}`);
    if (source.worksheetOrdinal) parts.push(`Worksheet ${source.worksheetOrdinal}: ${source.worksheetName}`);
    parts.push(origin.renderedPageNumber
      ? `Rendered page ${origin.renderedPageNumber}`
      : `Source page ${origin.originalPageNumber}`);
    return parts.join(" · ");
  }
  showClassification(advanced: boolean) {
    if (this.busy()) return;
    this.managerOpen.set(false);
    this.setClassificationAdvanced(advanced);
  }
  togglePlatform() {
    if (this.busy()) return;
    this.showClassification(true);
    this.platformOpen.set(!this.platformOpen());
  }
  setClassificationAdvanced(value: boolean) {
    if (this.busy()) return;
    this.classificationAdvanced.set(value);
    if (!value) {
      this.platformOpen.set(false);
      const current = this.packet();
      if (current) this.references.load(current);
      if (!this.packet()) this.classificationStage.set("upload");
      else if (this.packet()?.status === "approved" && !this.dirty()) this.classificationStage.set("export");
      else if (this.classificationStage() === "upload" || this.classificationStage() === "export") this.classificationStage.set("review");
    }
  }
  newClassification() {
    if (this.busy() || this.pendingUpload() || !this.mayDiscard()) return;
    ++this.selectionToken;
    clearTimeout(this.timer);
    this.packet.set(null); this.documents.set([]); this.selectedId.set("");
    this.references.load(null);
    this.dirty.set(false); this.stale.set(false); this.error.set(""); this.notice.set("");
    this.historyOpen.set(false); this.history.set([]);
    this.classificationStage.set("upload");
  }
  selectDocument(index: number) {
    const doc = this.documents()[index];
    if (!doc || this.busy()) return;
    this.selectedId.set(doc.pageIds[0]);
    this.classificationStage.set("review");
  }
  workflows = inject(WorkflowStore);
  managerOpen = signal(false);
  platformOpen = signal(false);
  platformTab = signal("team");
  platformTabs = [
    { id: "team", name: "Team access and tasks" },
    { id: "quality", name: "Quality and training" },
    { id: "references", name: "References and connections" },
    { id: "extraction", name: "Extraction and images" },
    { id: "cases", name: "Cases" },
    { id: "flows", name: "Processing flows" },
  ];
  async platformRefreshed() {
    if (this.dirty() || this.busy()) return;
    const id = this.packet()?.id;
    await this.initialize();
    if (id) await this.open(id);
  }
  catalogDirty = signal(false);
  workflowSelection = signal("");
  reprocessSelection = signal("");
  workflowFilter = signal("all");
  refKey = refKey;
  selectedWorkflow = computed(() => this.workflowSelection()
    ? this.workflows.published().find(w => refKey(w) === this.workflowSelection())
    : this.workflows.defaultEntry());
  shipmentRequired = computed(() => !!this.packet()?.workflow?.requiredIdentifierKinds.includes("shipment"));
  referenceLabel = computed(() => this.shipmentRequired() ? "Shipment ID" : "Business reference");
  referenceHint = computed(() => this.shipmentRequired() ? "Required – shipment number" : "Optional reference");
  references = inject(GuidedReferences);
  referencePolicy = computed(() => this.packet()?.workflow?.capabilities?.reference);
  guidedReferenceReview = computed(() => !this.classificationAdvanced() && (
    this.shipmentRequired() || !!this.referencePolicy() || !!this.packet()?.workflow?.capabilities?.clarifications
  ));
  guidedClaimRequired = computed(() => this.guidedReferenceReview() ||
    (!this.classificationAdvanced() && !this.reviewLink && !!this.packet()?.workflow?.capabilities?.extraction));
  referenceAction = signal("");
  referenceRequiredForRelease = computed(() => this.referencePolicy()?.["requireVerified"] === true);
  selectedReference = computed(() => {
    const p = this.packet(), d = this.selectedDoc();
    return p && d && !this.stale() ? this.references.result(p, d) : undefined;
  });
  previouslyVerified = computed(() => {
    const doc = this.selectedDoc();
    return doc && this.references.verdict()?.previouslyVerifiedDocumentIds.includes(doc.id);
  });
  duplicateRecordIds = computed(() => {
    const seen = new Set<string>(), duplicates = new Set<string>();
    for (const { recordId } of this.selectedReference()?.matches ?? []) {
      if (seen.has(recordId)) duplicates.add(recordId);
      seen.add(recordId);
    }
    return duplicates;
  });
  referencesNeedReview = computed(() => this.referenceRequiredForRelease() && (!this.references.verdict()?.allVerified
    || this.documents().some(d => this.references.result(this.packet()!, d)?.status !== "verified")));
  releaseBlocked = computed(() => this.stale() || (!!this.referencePolicy() && this.references.verdict()?.canRelease !== true));
  downloadsReady = computed(() => this.packet()?.status === "approved" && !this.reviewEditing() && !this.releaseBlocked());
  releaseMessage = computed(() => {
    if (this.stale()) return "Refresh the packet to confirm the current revision before downloading.";
    if (this.references.reading()) return "Checking verification for the approved revision…";
    if (this.references.readError()) return this.references.readError();
    switch (this.references.verdict()?.releaseBlocker) {
      case "extraction": return "Review the required extracted fields before export or delivery.";
      case "clarification": return "Resolve the clarification before export or delivery.";
      case "references": return "Export and delivery require verified references for every document in this revision.";
      default: return "Could not confirm release for this revision. Refresh the packet before downloading.";
    }
  });
  missingShipments = computed(() => this.shipmentRequired() ? this.documents().filter(d => d.type !== "unknown" && !d.businessReference.trim()) : []);
  reviewTypes = computed(() => {
    const types = this.packet()?.workflow?.types;
    return Array.isArray(types) ? types.map(t => ({ id: t.id, label: t.name })) : this.config()?.documentTypes ?? [];
  });
  inboxWorkflows = computed(() => [...new Map(this.packets().filter(p => p.workflow).map(p => [refKey(p.workflow), p.workflow!])).values()]);
  private http = inject(HttpClient);
  private destroy = inject(DestroyRef);
  private headers = new HttpHeaders({ "X-paprika": "1" });
  private timer?: ReturnType<typeof setTimeout>;
  private disposed = false;
  private selectionToken = 0;
  config = signal<Config | null>(null);
  packets = signal<Packet[]>([]);
  packet = signal<Packet | null>(null);
  documents = signal<Document[]>([]);
  selectedId = signal("");
  dirty = signal(false);
  packetBusy = signal(false);
  fieldEditing = signal(false);
  clarificationReason = linkedSignal<Packet | null, string>({ source: this.packet, computation: () => "" });
  clarifying = computed(() => !!this.clarificationReason().trim());
  reviewEditing = computed(() => this.dirty() || this.fieldEditing() || this.clarifying());
  busy = computed(() => this.packetBusy() || this.fieldEditing() || this.clarifying());
  error = signal("");
  notice = signal("");
  stale = signal(false);
  loading = signal(true);
  inboxSearch = signal("");
  statusFilter = signal("all");
  modeFilter = signal("all");
  statuses = [
    "queued",
    "processing",
    "review",
    "approved",
    "failed",
    "cancelled",
  ];
  pendingUpload = signal<{ files: File[]; key: string; workflow: VersionRef; workflowLabel: string } | null>(null);
  uploadUncertain = signal(false);
  uploadFailure = signal<IntakeError | null>(null);
  identifierCandidates = computed(() => {
    const pages = this.selectedDoc()?.pageIds ?? [];
    return (this.packet()?.identifierCandidates ?? []).filter((candidate) =>
      candidate.pageIds.some((id) => pages.includes(id)),
    );
  });
  guidedCandidates = computed(() => {
    const kinds = this.referencePolicy()?.["identifierKinds"];
    return this.identifierCandidates().filter(candidate => candidate.value.trim() && candidate.value.length <= 500
      && (!this.shipmentRequired() || candidate.kind === "shipment") && (!Array.isArray(kinds) || kinds.includes(candidate.kind)));
  });
  suggestedReferenceIds = computed(() => {
    const eligible = new Set(this.guidedCandidates().map(candidate => candidate.value));
    return this.selectedReference()?.candidateReferences?.filter(id => eligible.has(id)) ?? [];
  });
  derivedBusinessGroups = computed(() => {
    const groups = new Map<string, Document[]>();
    for (const document of this.documents()) {
      const reference = document.businessReference.trim();
      groups.set(reference, [...(groups.get(reference) ?? []), document]);
    }
    return [...groups].map(([reference, documents]) => ({
      reference,
      documents,
    }));
  });
  modes = ["simulation", "demo", "live"];
  visiblePackets = computed(() => {
    const search = this.inboxSearch().trim().toLowerCase();
    return this.packets().filter(
      (p) =>
        (this.statusFilter() === "all" || p.status === this.statusFilter()) &&
        (this.modeFilter() === "all" || p.mode === this.modeFilter()) &&
        (this.workflowFilter() === "all" || refKey(p.workflow) === this.workflowFilter()) &&
        (!search ||
          p.name.toLowerCase().includes(search) ||
          p.documents.some((d) =>
            d.businessReference.toLowerCase().includes(search),
          )),
    );
  });
  historyOpen = signal(false);
  historyLoading = signal(false);
  historyError = signal("");
  history = signal<PacketRevision[]>([]);
  private historyToken = 0;
  selected = computed(() =>
    this.packet()?.pages.find((p) => p.id === this.selectedId()),
  );
  selectedDoc = computed(() =>
    this.documents().find((d) => d.pageIds.includes(this.selectedId())),
  );
  uploadCheck = computed(() => {
    const entry = this.selectedWorkflow(), config = this.config();
    if (this.workflows.loading() || this.loading()) return { ready: false, text: "Checking workflow readiness…" };
    if (!entry?.workflow || !config || this.workflows.error()) return { ready: false, text: "Workflow unavailable for upload." };
    const { classifierProviders, pageReaders, canUpload } = this.workflows.catalog();
    const classifier = entry.workflow.mode === "live" ? classifierInfo(entry.workflow, classifierProviders, entry) : null;
    const reader = pageReaderInfo(entry.workflow, pageReaders, config.ocrConfigured, entry);
    const ready = canUpload && (classifier?.ready ?? true) && reader.ready;
    const details = classifier ? `${classifier.status} · ${reader.text}`
      : entry.workflow.pageReader ? `Simulation · Local keyword rules · ${reader.text}` : "Simulation · Local rules, no OCR";
    const status = !canUpload ? "Administrator access required to upload." : ready ? "Ready to upload." : "Workflow unavailable for upload.";
    return { ready, text: `${details}. ${status}` };
  });
  readonly pageReaderNames = pageReaderNames;
  readonly localClassification = computed(() => this.packet()?.mode === "simulation" || this.packet()?.workflow?.providerProfile === "local");
  uploadReady = computed(() => this.uploadCheck().ready);
  private reviewAvailable = computed(() =>
    !!this.packet() && ["review", "approved"].includes(this.packet()!.status) &&
    !this.packetBusy() && !this.linkBlocked() && !this.stale() &&
    !(this.guidedClaimRequired() && this.references.accessMessage()),
  );
  editable = computed(() => this.reviewAvailable() && !this.fieldEditing() && !this.clarifying());
  canClarify = computed(() => this.reviewAvailable() && !this.fieldEditing() && !this.dirty());
  fieldReviewBlocked = computed(() => !this.reviewAvailable() || this.dirty() || this.clarifying());
  private readonly query = new URLSearchParams(window.location.search);
  readonly reviewLink = readReviewLink(this.query);
  readonly linkedPanel = viewChild<OperationsPanelComponent>("linkedPanel");
  readonly linkedFields = viewChild(PacketFieldsComponent);
  readonly linkBlocked = computed(() => !!this.reviewLink && !this.linkedPanel()?.canEditLinked());

  selectLinked(packet: Packet | null) {
    if (packet) {
      this.accept(packet);
      return;
    }
    ++this.historyToken;
    this.packet.set(null);
    this.documents.set([]);
    this.packets.set([]);
    this.references.load(null);
    this.history.set([]);
    this.selectedId.set("");
    this.dirty.set(false);
    this.stale.set(false);
    this.error.set("");
    this.notice.set("");
  }

  private closeLinked(packet: Packet) {
    this.linkedPanel()?.finish(packet);
    this.selectLinked(null);
    window.scrollTo(0, 0);
  }

  constructor() {
    if (this.reviewLink) {
      this.classificationAdvanced.set(true);
      this.loading.set(false);
    } else {
      if (this.query.get("queue") === "reviews") this.togglePlatform();
      void this.initialize();
    }
    const beforeUnload = (e: BeforeUnloadEvent) => {
      if (this.reviewEditing() || this.catalogDirty()) {
        e.preventDefault();
      }
    };
    window.addEventListener("beforeunload", beforeUnload);
    this.destroy.onDestroy(() => {
      this.disposed = true;
      clearTimeout(this.timer);
      window.removeEventListener("beforeunload", beforeUnload);
    });
  }
  async initialize() {
    this.loading.set(true);
    this.error.set("");
    try {
      const [config, packets] = await Promise.all([
        firstValueFrom(this.http.get<Config>("/api/config")),
        firstValueFrom(this.http.get<Packet[]>("/api/packets")),
      ]);
      this.config.set(config);
      this.packets.set(Array.isArray(packets) ? packets.map(p => this.normalizePacket(p)) : []);
      await this.workflows.load();
    } catch (e) {
      if (e instanceof HttpErrorResponse && (e.status === 401 || e.status === 403)) {
        this.config.set(null);
        this.workflows.clear();
        this.packets.set([]);
        this.packet.set(null);
        this.documents.set([]);
        this.selectedId.set("");
        this.history.set([]);
        this.platformOpen.set(true);
        this.classificationAdvanced.set(true);
        this.platformTab.set("team");
      }
      this.fail(
        e,
        e instanceof HttpErrorResponse && e.status === 401
          ? "Sign in through Platform tools to access shared review."
          : "Could not connect to the API. Check the backend and your access, then reconnect.",
      );
    } finally {
      this.loading.set(false);
    }
  }
  label(type: string) {
    return (
      this.reviewTypes().find((t) => t.id === type)?.label ?? type
    );
  }
  page(id: string) {
    return this.packet()?.pages.find((p) => p.id === id);
  }
  private accept(p: Packet) {
    p = this.normalizePacket(p);
    if (this.packet()?.id !== p.id) {
      this.classificationStage.set(p.status === "approved" ? "export" : "review");
      this.reprocessSelection.set("");
      ++this.historyToken;
      this.historyOpen.set(false);
      this.historyLoading.set(false);
      this.historyError.set("");
      this.history.set([]);
    }
    this.packet.set(p);
    this.references.load(p);
    if (p.status === "approved") this.classificationStage.set("export");
    else if (this.classificationStage() === "export") this.classificationStage.set("review");
    this.documents.set(structuredClone(p.documents));
    this.dirty.set(false);
    this.stale.set(false);
    if (!p.pages.some((x) => x.id === this.selectedId()))
      this.selectedId.set(p.pages[0]?.id ?? "");
    this.upsert(p);
    this.poll();
    return p;
  }
  private normalizePacket(p: Packet): Packet {
    return {
      ...p,
      workflow: p.workflow ? {
        ...p.workflow,
        identifierKinds: Array.isArray(p.workflow.identifierKinds) ? p.workflow.identifierKinds : [],
        requiredIdentifierKinds: Array.isArray(p.workflow.requiredIdentifierKinds) ? p.workflow.requiredIdentifierKinds : [],
        defaultSplit: { ...splitPolicy(), ...p.workflow.defaultSplit },
        types: (Array.isArray(p.workflow.types) ? p.workflow.types : []).filter(Boolean).map(type => ({ ...type, split: { ...splitPolicy("inherit"), ...type.split }, keywords: Array.isArray(type.keywords) ? type.keywords : [] })),
      } : undefined,
      pages: (Array.isArray(p.pages) ? p.pages : []).map(page => ({ ...page, reviewReasons: Array.isArray(page.reviewReasons) ? page.reviewReasons : [] })),
      documents: (Array.isArray(p.documents) ? p.documents : []).map(doc => ({ ...doc, pageIds: Array.isArray(doc.pageIds) ? doc.pageIds : [], reviewReasons: Array.isArray(doc.reviewReasons) ? doc.reviewReasons : [], businessReference: doc.businessReference ?? "" })),
      identifierCandidates: (Array.isArray(p.identifierCandidates) ? p.identifierCandidates : []).map(candidate => ({ ...candidate, pageIds: Array.isArray(candidate.pageIds) ? candidate.pageIds : [] })),
    };
  }
  fieldSaved(packet: Packet) {
    const current = this.packet();
    if (this.dirty() || !current || current.id !== packet.id || current.revision + 1 !== packet.revision) return;
    if (this.reviewLink) return this.closeLinked(packet);
    this.accept(packet);
    this.notice.set("Field correction saved. Review and approve this revision before delivery.");
    if (this.historyOpen()) void this.loadHistory();
  }
  previewCreated(packet: Packet) {
    this.accept(packet);
    this.managerOpen.set(false);
    this.notice.set("Sample preview opened. Test runs can be reviewed and exported, but cannot be delivered.");
  }
  private upsert(p: Packet) {
    this.packets.update((all) => [p, ...all.filter((x) => x.id !== p.id)]);
  }
  private mayDiscard() {
    return (
      !this.dirty() || window.confirm("Discard your unsaved review changes?")
    );
  }
  async open(id: string) {
    if (this.reviewLink) { window.location.reload(); return; }
    if (this.busy() || !this.mayDiscard()) return;
    const token = ++this.selectionToken;
    clearTimeout(this.timer);
    this.packetBusy.set(true);
    this.error.set("");
    this.notice.set("");
    try {
      const p = await firstValueFrom(
        this.http.get<Packet>("/api/packets/" + encodeURIComponent(id)),
      );
      if (token === this.selectionToken) this.accept(p);
    } catch (e) {
      this.fail(e, "Could not load this packet. Try again.");
    } finally {
      this.packetBusy.set(false);
    }
  }
  async demo() {
    if (!this.workflows.catalog().canUpload || this.busy() || !this.mayDiscard()) return;
    this.packetBusy.set(true);
    this.error.set("");
    this.notice.set("");
    clearTimeout(this.timer);
    try {
      this.accept(
        await firstValueFrom(
          this.http.post<Packet>(
            "/api/packets/demo",
            {},
            { headers: this.headers },
          ),
        ),
      );
    } catch (e) {
      this.fail(
        e,
        "Could not create a sample packet. Check the backend and try again.",
      );
    } finally {
      this.packetBusy.set(false);
    }
  }
  async upload(event: Event) {
    const input = event.target as HTMLInputElement;
    const files = Array.from(input.files ?? []);
    input.value = "";
    if (!files.length || !this.uploadReady() || this.busy()) return;
    if (this.pendingUpload()) {
      this.error.set("Retry the pending upload before submitting another packet.");
      return;
    }
    if (
      files.reduce((n, f) => n + f.size, 0) >
      Math.min(this.config()?.maxUploadMb ?? 25, 25) * 1024 * 1024
    ) {
      this.error.set(
        "The selected files exceed the " +
          this.config()?.maxUploadMb +
          " MB upload limit. Choose a smaller packet.",
      );
      return;
    }
    if (!this.mayDiscard()) return;
    const selected = this.selectedWorkflow();
    if (!selected) return;
    this.pendingUpload.set({ files, key: crypto.randomUUID(), workflow: { id: selected.id, version: selected.version }, workflowLabel: `${selected.name} v${selected.version}` });
    await this.submitUpload();
  }
  async retryUpload() {
    if (!this.pendingUpload() || !this.mayDiscard()) return;
    await this.submitUpload();
  }
  chooseDifferentFiles() {
    if (this.busy() || this.uploadUncertain() || this.uploadFailure()?.accepted !== false) return;
    this.pendingUpload.set(null);
    this.uploadFailure.set(null);
    this.uploadUncertain.set(false);
    this.chooseUpload();
  }
  private async submitUpload() {
    const submission = this.pendingUpload();
    if (!submission || this.busy()) return;
    const earlierAttemptUnconfirmed = this.uploadUncertain();
    const data = new FormData();
    submission.files.forEach((f) => data.append("files", f));
    data.append("workflowId", submission.workflow.id);
    data.append("workflowVersion", String(submission.workflow.version));
    this.packetBusy.set(true);
    this.error.set("");
    this.uploadFailure.set(null);
    this.notice.set("");
    clearTimeout(this.timer);
    try {
      this.accept(
        await firstValueFrom(
          this.http.post<Packet>("/api/packets", data, {
            headers: this.headers.set("Idempotency-Key", submission.key),
          }),
        ),
      );
      this.pendingUpload.set(null);
      this.uploadUncertain.set(false);
    } catch (e) {
      const body = e instanceof HttpErrorResponse ? e.error as IntakeError | null : null;
      const confirmedRejection = body?.accepted === false && Array.isArray(body.files);
      const recoverable = e instanceof HttpErrorResponse && (e.status === 0 || e.status >= 500);
      // A rejection before replay lookup only describes this attempt. It cannot rule
      // out a previous successful upload whose response never reached this client.
      const unconfirmed = earlierAttemptUnconfirmed || (recoverable && !confirmedRejection);
      this.uploadUncertain.set(unconfirmed);
      if (!unconfirmed && !recoverable) this.pendingUpload.set(null);
      if (confirmedRejection && !unconfirmed) {
        this.uploadFailure.set(body);
      } else {
        this.fail(
          e,
          unconfirmed
            ? "The upload result is uncertain. Retry upload to safely check or submit the same files without duplicate processing."
            : "Upload failed. Check the service configuration and file sizes, then choose files again.",
        );
      }
    } finally {
      this.packetBusy.set(false);
      this.poll();
    }
  }
  private poll() {
    clearTimeout(this.timer);
    const p = this.packet();
    if (this.disposed || !p || !["queued", "processing"].includes(p.status))
      return;
    this.timer = setTimeout(async () => {
      const selectionToken = this.selectionToken;
      try {
        const next = await firstValueFrom(
          this.http.get<Packet>("/api/packets/" + encodeURIComponent(p.id)),
        );
        if (this.disposed || this.packet()?.id !== p.id) return;
        if (
          selectionToken !== this.selectionToken ||
          this.busy() ||
          this.packet()?.revision !== p.revision
        ) {
          this.poll();
          return;
        }
        this.upsert(next);
        if (!this.dirty()) this.accept(next);
      } catch (e) {
        this.fail(
          e,
          "Processing status could not be refreshed. Retrying automatically.",
        );
        this.poll();
      }
    }, 2000);
  }
  change(id: string, field: "type" | "businessReference", value: string) {
    const document = this.documents().find(d => d.id === id);
    if (!this.editable() || !document || document[field] === value) return;
    this.error.set("");
    this.documents.update((ds) =>
      ds.map((d) => (d.id === id ? { ...d, [field]: value } : d)),
    );
    this.markDirty();
  }
  private markDirty() {
    this.dirty.set(true);
    if (this.classificationStage() === "export") this.classificationStage.set("review");
    this.notice.set("");
  }
  move(targetId: string) {
    if (!targetId || targetId === this.selectedDoc()?.id) return;
    this.relocatePage(this.selectedId(), targetId === 'new' ? null : targetId,
      this.documents().find(d => d.id === targetId)?.pageIds.length ?? 0);
  }
  dropPage(event: CdkDragDrop<string, string, { pageId: string; packetId: string }>) {
    if (!event.isPointerOverContainer || event.item.data.packetId !== this.packet()?.id) return;
    const source = this.documents().find(d => d.id === event.previousContainer.data);
    if (!source?.pageIds.includes(event.item.data.pageId)) return;
    this.relocatePage(event.item.data.pageId, event.container.data === 'new' ? null : event.container.data, event.currentIndex);
  }
  private relocatePage(pageId: string, targetId: string | null, position: number) {
    if (!this.editable() || !Number.isInteger(position) || position < 0) return;
    const docs = structuredClone(this.documents());
    const source = docs.find(d => d.pageIds.includes(pageId));
    if (!source) return;
    let target = docs.find(d => d.id === targetId);
    if (targetId === null) {
      if (source.pageIds.length === 1) return;
      target = { id: crypto.randomUUID(), type: source.type, pageIds: [], businessReference: '', reviewReasons: [] };
      docs.splice(docs.indexOf(source) + 1, 0, target);
    }
    if (!target || position > target.pageIds.length) return;
    const previous = source.pageIds.indexOf(pageId);
    if (source === target && previous === position) return;
    source.pageIds.splice(previous, 1);
    const insertion = Math.min(position, target.pageIds.length);
    target.pageIds.splice(insertion, 0, pageId);
    const remaining = docs.filter(d => d.pageIds.length);
    this.documents.set(remaining);
    this.selectedId.set(pageId);
    this.markDirty();
    this.notice.set(`Page moved to document ${remaining.indexOf(target) + 1}, position ${insertion + 1}.`);
  }
  async save(approve: boolean, clarification?: ClarificationChange) {
    const packet = this.packet();
    if (!packet || (clarification ? !this.canClarify() : !this.editable())) return;
    if (approve && packet.clarification && !packet.clarification.resolution) return;
    this.packetBusy.set(true);
    this.error.set("");
    try {
      await this.persistReview(packet, approve, clarification);
    } catch (e) {
      if (this.packet() !== packet) return;
      if (approve && e instanceof HttpErrorResponse && e.status === 409
          && e.error?.reason === "extractionIncomplete" && e.error?.revision === packet.revision) {
        this.notice.set("");
        this.fail(e, this.dirty()
          ? "Approval not saved. Save the draft, then correct the extracted fields before approving."
          : "Correct the extracted fields before approving.");
        return;
      }
      this.reviewFailure(e, "Could not save. Your edits are preserved.");
    } finally {
      this.packetBusy.set(false);
    }
  }
  private async persistReview(packet: Packet, approve: boolean, clarification?: ClarificationChange): Promise<Packet> {
    const ids = this.documents().flatMap((d) => d.pageIds);
    if (
      ids.length !== packet.pages.length ||
      new Set(ids).size !== ids.length ||
      packet.pages.some((p) => !ids.includes(p.id))
    ) {
      throw new Error(
        "Every source page must belong to exactly one document. Refresh the packet to recover.",
      );
    }
    const review = { revision: packet.revision, documents: this.documents(), approve, clarification };
    const put = () => firstValueFrom(this.http.put<Packet>("/api/packets/" + encodeURIComponent(packet.id) + "/review", review, { headers: this.headers }));
    const saved = this.guidedClaimRequired()
      ? await this.references.withClaim(packet, () => this.packet() === packet && this.documents() === review.documents, put)
      : await put();
    if (this.packet() !== packet || saved.id !== packet.id || saved.revision !== packet.revision + 1)
      throw new Error("Could not confirm the saved revision. Refresh the packet.");
    if (this.reviewLink) {
      if (!['review', 'approved'].includes(saved.status)) throw new Error("Could not confirm review status.");
      this.closeLinked(saved);
      return saved;
    }
    const accepted = this.accept(saved);
    this.notice.set(saved.status === "approved" ? "Packet approved."
      : packet.status === "approved" ? "Changes saved. Previous approval was cleared; approve this revised packet to export." : "Draft saved.");
    if (this.historyOpen()) await this.loadHistory();
    return accepted;
  }
  private reviewFailure(e: unknown, fallback: string) {
    if (e instanceof ClaimUnavailable) {
      this.notice.set("");
      this.error.set(e.message + (this.dirty() ? " Your unsaved edits are still here." : ""));
      return;
    }
    if (!(e instanceof HttpErrorResponse) || e.status !== 400) {
      this.stale.set(true);
      this.notice.set("");
      fallback += " Refresh the packet before retrying." + (this.reviewEditing() ? " Copy any edits you want to keep before refreshing." : "");
    }
    this.fail(e, e instanceof Error && !(e instanceof HttpErrorResponse) ? `${e.message} ${fallback}` : fallback);
  }
  async retry() {
    const p = this.packet();
    if (!p || this.busy()) return;
    this.packetBusy.set(true);
    this.error.set("");
    try {
      this.accept(
        await firstValueFrom(
          this.http.post<Packet>(
            "/api/packets/" + encodeURIComponent(p.id) + "/retry",
            {},
            { headers: this.headers },
          ),
        ),
      );
    } catch (e) {
      this.fail(e, "Retry failed. Check backend configuration and try again.");
    } finally {
      this.packetBusy.set(false);
    }
  }
  readonly held = computed(() => {
    const clarification = this.packet()?.clarification;
    return !!clarification && !clarification.resolution;
  });
  async lifecycle(action: "reprocess" | "cancel") {
    const p = this.packet();
    if (!p || this.busy() || this.stale() || (action === "reprocess" && this.held())) return;
    const active = ["queued", "processing"].includes(p.status);
    if ((action === "cancel" && !active) || (action === "reprocess" && active))
      return;
    if (action === "reprocess" && this.reprocessSelection() && !this.workflows.published().some(w => refKey(w) === this.reprocessSelection())) {
      this.error.set("The selected reprocessing workflow is no longer published. Choose a published version or keep the parent snapshot.");
      return;
    }
    if (!this.mayDiscard()) return;
    this.packetBusy.set(true);
    this.error.set("");
    clearTimeout(this.timer);
    try {
      const next = await firstValueFrom(
        this.http.post<Packet>(
          `/api/packets/${encodeURIComponent(p.id)}/${action}`,
          { revision: p.revision, ...(action === "reprocess" ? this.reprocessWorkflow() : {}) },
          { headers: this.headers },
        ),
      );
      this.accept(next);
      this.notice.set(
        action === "reprocess"
          ? "New processing run queued. The original run is preserved."
          : "Processing cancelled. You can start a new run when ready.",
      );
    } catch (e) {
      if (e instanceof HttpErrorResponse && e.status === 409)
        this.stale.set(true);
      this.fail(
        e,
        "The packet could not be updated. Refresh the packet and try again.",
      );
    } finally {
      this.packetBusy.set(false);
      this.poll();
    }
  }
  private reprocessWorkflow() {
    const selected = this.workflows.published().find(w => refKey(w) === this.reprocessSelection());
    return selected ? { workflowId: selected.id, workflowVersion: selected.version } : {};
  }
  async checkShipment(selection?: { result: ReferenceResult; recordId: string }) {
    const initial = this.packet(), doc = this.selectedDoc();
    if (!initial || !doc?.businessReference.trim() || !this.referencePolicy() || !this.editable()) return;
    if (selection && (this.dirty() || this.selectedReference() !== selection.result)) return;
    this.packetBusy.set(true);
    this.referenceAction.set(selection ? "Confirming the selected record…" : "Checking the reference…");
    this.error.set("");
    this.notice.set("");
    const token = this.selectionToken;
    let current = initial;
    const stillSelected = () => this.packet() === current && this.selectionToken === token && this.selectedDoc()?.id === doc.id;
    let saving = this.dirty();
    try {
      if (saving) current = await this.persistReview(initial, false);
      saving = false;
      if (!stillSelected() || this.selectedDoc()?.businessReference !== doc.businessReference) return;
      const check = () => selection
        ? this.references.verify(current, selection.result, selection.recordId)
        : this.references.lookup(current, doc);
      // Linked reviews use the explicitly claimed lease. Never open or reclaim one implicitly.
      if (this.reviewLink) await check();
      else await this.references.withClaim(current, stillSelected, check);
    } catch (e) {
      if (stillSelected()) {
        const validation = e instanceof HttpErrorResponse && e.status === 400;
        this.reviewFailure(e, saving ? (validation ? "Correct the draft and try again." : "Draft save was not confirmed. Your edits are preserved.")
          : selection ? "Verification was not confirmed." : "Reference check could not be completed.");
      }
    } finally {
      this.referenceAction.set("");
      this.packetBusy.set(false);
    }
  }
  async clearVerifiedReference(result: ReferenceResult) {
    if (!this.editable() || this.dirty() || this.selectedReference() !== result || result.status !== "verified") return;
    this.useReference("");
    await this.save(false);
  }
  refreshReviewAccess() {
    // Refresh only access and reference checks, not the packet or field draft.
    if (this.packetBusy() || this.stale()) return;
    this.error.set("");
    this.references.load(this.packet());
  }
  // Lowest page score in the document; scores are uncalibrated, so this only directs reviewer attention.
  classification(doc: Document) {
    const pages = (this.packet()?.pages ?? []).filter((p) => doc.pageIds.includes(p.id));
    if (!pages.length) return null;
    const changed = pages.some((p) => p.predictedType !== doc.type);
    const score = Math.min(...pages.map((p) => p.confidence));
    const boundary = pages.some((p) => p.startProbability > 0.25 && p.startProbability < 0.75);
    const mode = this.packet()?.mode;
    return {
      changed,
      percent: Math.round(score * 100),
      boundary,
      uncertain: !changed && (doc.type === "unknown" || score < 0.8 || boundary),
      kind: mode === "simulation" ? "rule score" : mode === "demo" ? "sample score" : "model confidence",
    };
  }
  useReference(value: string) {
    const doc = this.selectedDoc();
    if (doc) this.change(doc.id, "businessReference", value);
  }
  private downloadUrl(path: string) {
    const packet = this.packet()!;
    return `/api/packets/${encodeURIComponent(packet.id)}/${path}?revision=${packet.revision}`;
  }
  exportUrl() {
    return this.downloadUrl("export");
  }
  documentDownloadUrl(id: string) {
    return this.downloadUrl(`documents/${encodeURIComponent(id)}/download`);
  }
  clearFilters() {
    this.inboxSearch.set("");
    this.statusFilter.set("all");
    this.modeFilter.set("all");
    this.workflowFilter.set("all");
  }
  async toggleHistory() {
    this.historyOpen.update((open) => !open);
    if (this.historyOpen()) await this.loadHistory();
  }
  async loadHistory() {
    const id = this.packet()?.id;
    if (!id) return;
    const token = ++this.historyToken;
    this.historyLoading.set(true);
    this.historyError.set("");
    try {
      const history = await firstValueFrom(
        this.http.get<PacketRevision[]>(
          "/api/packets/" + encodeURIComponent(id) + "/history",
        ),
      );
      if (token === this.historyToken && this.packet()?.id === id)
        this.history.set((Array.isArray(history) ? history : []).map(h => ({ ...h, documents: Array.isArray(h.documents) ? h.documents : [] })).sort((a, b) => a.revision - b.revision));
    } catch {
      if (token === this.historyToken)
        this.historyError.set("Could not load revision history. Try again.");
    } finally {
      if (token === this.historyToken) this.historyLoading.set(false);
    }
  }
  private fail(e: unknown, fallback: string) {
    // Only expose the API's explicit user-facing error field, never raw responses.
    const body: unknown = e instanceof HttpErrorResponse ? e.error : null;
    const message =
      body &&
      typeof body === "object" &&
      "error" in body &&
      typeof body.error === "string"
        ? body.error.trim()
        : "";
    this.error.set(
      message ? `${fallback} ${message.slice(0, 1000)}` : fallback,
    );
  }
}

import { Component, DestroyRef, ElementRef, EventEmitter, Input, OnChanges, OnInit, Output, inject, signal, viewChild } from "@angular/core";
import { DatePipe } from "@angular/common";
import { FormsModule } from "@angular/forms";
import { HttpClient, HttpErrorResponse } from "@angular/common/http";
import { firstValueFrom, Subject, takeUntil } from "rxjs";
import type { Packet } from "./models";
import { ReviewLink, reviewUrl } from "./reviewer-link";

interface Identity { name: string; roles: string[]; workflows: string[]; administrator: boolean; }
export interface Session { mode: string; authenticated: boolean; identity: Identity | null; }
interface TaskEvent { at: string; actor: string; action: string; revision: number; outcome: string | null; }
export interface ReviewTask { id: string; packetId: string; workflowId: string; packetRevision: number; revision: number; state: string; priority: number; createdAt: string; dueAt: string; claimedBy: string | null; leaseUntil: string | null; outcome: string | null; history: TaskEvent[]; }
interface QueueTask extends ReviewTask { documentTypes?: string[]; awaitingClarification?: boolean; overdue?: boolean; }
interface Worklist {
  identity: Identity;
  items: { task: ReviewTask; documentTypes: string[]; awaitingClarification: boolean; overdue: boolean }[];
  counts: Record<string, number>;
  page: number; pageSize: number; total: number;
  workflows: string[]; owners: string[]; documentTypes: string[];
}
function initialFilters() {
  return { view: "active", sort: "priority", workflow: "", documentType: "", owner: "", pageSize: 20 };
}
interface Candidate { packetId: string; revision: number; eligible: boolean; reasons: string[]; }
interface Retention { policy: { minimumAgeDays: number; executionEnabled: boolean }; executionMode: string; candidates: Candidate[]; }
interface PurgePlan { packetId: string; eligible: boolean; blockers: string[]; }
interface PurgePreview extends PurgePlan { revision: number; confirmed: boolean; }
interface ScheduleDraft {
  revision: number; priority: number | null; due: string;
  originalPriority: number; originalDue: string;
}

function localMinute(date: Date): string {
  return new Date(date.getTime() - date.getTimezoneOffset() * 60000).toISOString().slice(0, 16);
}

@Component({
  selector: "app-operations-panel",
  standalone: true,
  imports: [FormsModule, DatePipe],
  templateUrl: "./operations-panel.html",
  styleUrl: "./operations-panel.css",
})
export class OperationsPanelComponent implements OnInit, OnChanges {
  @Input() link: ReviewLink | null = null;
  @Input() editing = false;
  @Input() saving = false;
  @Output() selected = new EventEmitter<Packet | null>();
  readonly reviewUrl = reviewUrl;
  readonly result = signal("");
  readonly nextReview = signal("");
  readonly expired = signal(false);
  private leaseTimer?: ReturnType<typeof setTimeout>;
  private destroy = inject(DestroyRef);

  constructor() {
    this.destroy.onDestroy(() => {
      clearTimeout(this.leaseTimer);
      this.cancelRetention.next();
    });
  }

  canEditLinked(): boolean {
    const task = this.tasks()[0];
    const session = this.session();
    return !!task && !!session?.authenticated && !this.busy() && !this.expired() && this.canReview()
      && (this.administrator() || !!session.identity?.workflows.includes(task.workflowId))
      && (session.mode === "local" || this.owned(task));
  }

  private showTask(task: ReviewTask): void {
    this.tasks.set([task]);
    clearTimeout(this.leaseTimer);
    this.expired.set(false);
    if (this.owned(task) && task.leaseUntil) {
      this.leaseTimer = setTimeout(() => this.expired.set(true), Math.max(0, Date.parse(task.leaseUntil) - Date.now()));
    }
  }

  finish(packet: Packet): void {
    this.tasks.set([]);
    clearTimeout(this.leaseTimer);
    this.expired.set(false);
    this.nextReview.set(packet.status === "review" ? reviewUrl(packet.id, packet.revision) : "");
    this.result.set(packet.status === "approved"
      ? `Review complete. Packet approved at revision ${packet.revision}.`
      : `Review complete for this revision. Returned for correction at revision ${packet.revision}; approval is still required.`);
  }

  private async loadLinked(link: ReviewLink): Promise<void> {
    const { packetId, revision } = link;
    const packet = await firstValueFrom(this.http.get<Packet>(`/api/packets/${encodeURIComponent(packetId)}`));
    if (packet.id !== packetId) throw new Error("Review unavailable. Check the link.");
    if (packet.revision !== revision || !["review", "approved"].includes(packet.status)) {
      if (packet.revision > revision && ["review", "approved"].includes(packet.status)) {
        const approved = packet.status === "approved";
        if (!approved) this.nextReview.set(reviewUrl(packet.id, packet.revision));
        this.result.set(`This link is stale. Review closed for the requested revision. Revision ${packet.revision} ${approved ? 'is approved' : 'requires review'}.`);
      } else this.result.set("This revision is not available for review.");
      return;
    }
    const tasks = await firstValueFrom(this.http.get<ReviewTask[]>(`${this.base}/tasks`, { params: { packetId } }));
    const task = tasks.find(t => t.packetId === packetId && t.packetRevision === revision && t.workflowId === packet.workflow?.id);
    if (!task || !["available", "claimed"].includes(task.state)) {
      this.result.set(`Review closed or unavailable. Packet status: ${packet.status}.`);
      return;
    }
    this.showTask(task);
    this.selected.emit(packet);
  }

  @Input() packetId = "";
  @Input() revision = 0;
  @Output() refreshed = new EventEmitter<void>();
  private http = inject(HttpClient);
  private base = "/api/operations-platform";
  session = signal<Session | null>(null);
  tasks = signal<QueueTask[]>([]);
  queue = signal<Worklist | null>(null);
  readonly views = [
    { id: "active", label: "Active" }, { id: "mine", label: "Mine" },
    { id: "available", label: "Available" }, { id: "overdue", label: "Overdue" },
    { id: "clarification", label: "Awaiting clarification" }, { id: "history", label: "History" },
  ];
  filters = initialFilters();
  page = 1;
  retentionOpen = false;
  private retentionPending = false;
  private readonly retentionDetails = viewChild<ElementRef<HTMLDetailsElement>>("retentionDetails");
  private readonly cancelRetention = new Subject<void>();
  private selectionChanged = false;
  retention = signal<Retention | null>(null);
  plan = signal<PurgePreview | null>(null);
  error = signal("");
  busy = signal(false);
  token = "";
  showAll = true;
  leaseSeconds = 900;
  drafts = new Map<string, ScheduleDraft>();
  private archiveTarget: Pick<Candidate, "packetId" | "revision"> | null = null;
  private previewGeneration = 0;

  ngOnChanges(): void {
    this.clearConfirmations();
    if (!this.link && !this.showAll) {
      this.tasks.set([]); this.queue.set(null);
      if (!this.packetId) this.showAll = true;
      if (this.busy()) this.selectionChanged = true;
      else this.filter();
    }
  }

  filter(page = 1): void {
    this.page = page;
    void this.run(() => this.load());
  }
  resetFilters(): void {
    this.filters = initialFilters(); this.showAll = true;
    this.filter();
  }
  private clearTeam(): void {
    this.tasks.set([]); this.queue.set(null); this.drafts.clear();
    this.filters = initialFilters(); this.page = 1; this.showAll = true;
    this.retentionOpen = this.retentionPending = false;
    this.cancelRetention.next(); this.retention.set(null);
    this.clearConfirmations();
  }
  toggleRetention(open: boolean): void {
    if (open === this.retentionOpen) return;
    this.retentionOpen = this.retentionPending = open;
    this.clearConfirmations(); this.retention.set(null);
    if (!open) this.cancelRetention.next();
    else if (!this.busy()) void this.run(() => this.loadRetention());
  }
  private canPreviewRetention(): boolean {
    // The native disclosure can close before its asynchronous toggle event fires.
    return !this.destroy.destroyed && !this.link && this.retentionOpen && !!this.retentionDetails()?.nativeElement.open
      && !!this.session()?.authenticated && this.administrator();
  }
  private async loadRetention(): Promise<void> {
    // An explicit refresh also satisfies an expansion queued during its worklist read.
    this.retentionPending = false;
    if (!this.canPreviewRetention()) return;
    this.retention.set(null);
    const result = await firstValueFrom(
      this.http.get<Retention>(`${this.base}/retention`).pipe(takeUntil(this.cancelRetention)),
      { defaultValue: null },
    );
    if (result && this.canPreviewRetention()) this.retention.set(result);
  }

  private clearConfirmations(): void {
    this.previewGeneration++;
    this.archiveTarget = null;
    this.plan.set(null);
  }

  administrator(): boolean { return this.session()?.identity?.administrator ?? false; }
  canReview(): boolean { return this.administrator() || (this.session()?.identity?.roles.includes("reviewer") ?? false); }
  owned(task: ReviewTask): boolean { return task.state === "claimed" && task.claimedBy === this.session()?.identity?.name; }
  async ngOnInit(): Promise<void> { await this.refresh(); }
  reload(): void {
    if (this.link) window.location.reload();
    else void this.refresh();
  }
  async refresh(): Promise<void> {
    await this.run(async () => {
      const session = await firstValueFrom(this.http.get<Session>(`${this.base}/session`));
      if (this.destroy.destroyed) return;
      if (!session.authenticated || JSON.stringify(session.identity) !== JSON.stringify(this.session()?.identity)) this.clearTeam();
      this.session.set(session);
      if (!session.authenticated) return;
      await this.load();
      await this.loadRetention();
    });
  }
  private async load(): Promise<void> {
    if (this.link) return this.loadLinked(this.link);
    const { view, sort, workflow, documentType, owner, pageSize } = this.filters;
    const params: Record<string, string | number> = { view, sort, pageSize, page: this.page };
    if (!this.showAll) params['packetId'] = this.packetId;
    if (workflow) params['workflow'] = workflow;
    if (documentType) params['documentType'] = documentType;
    if (owner) params['owner'] = owner;
    const result = await firstValueFrom(this.http.get<Worklist>(`${this.base}/worklist`, { params }));
    if (this.destroy.destroyed) return;
    if (JSON.stringify(result.identity) !== JSON.stringify(this.session()?.identity)) {
      this.clearTeam(); this.session.set(null);
      throw new Error("Access changed. Refresh to load your current queue.");
    }
    if (this.selectionChanged) return;
    const tasks = result.items.map(({ task, ...details }) => ({ ...task, ...details }));
    // Keep the selected filter visible when its last matching claim is released.
    for (const [value, options] of [[owner, result.owners], [workflow, result.workflows], [documentType, result.documentTypes]] as const) {
      if (value && !options.includes(value)) options.push(value);
    }
    const drafts = new Map<string, ScheduleDraft>();
    if (this.administrator()) {
      // Off-page drafts keep only actual edits. A returning row must still be open
      // and match the revision the administrator edited.
      for (const [id, draft] of this.drafts) {
        if (draft.priority !== draft.originalPriority || draft.due !== draft.originalDue) drafts.set(id, draft);
      }
      for (const task of tasks) {
        if (task.state !== "available" && task.state !== "claimed") {
          drafts.delete(task.id);
          continue;
        }
        if (drafts.get(task.id)?.revision === task.revision) continue;
        const due = localMinute(new Date(task.dueAt));
        drafts.set(task.id, {
          revision: task.revision, priority: task.priority, due,
          originalPriority: task.priority, originalDue: due,
        });
      }
    }
    this.drafts = drafts;
    this.page = result.page;
    this.tasks.set(tasks); this.queue.set(result);
  }
  async signIn(): Promise<void> {
    const token = this.token;
    this.token = "";
    await this.run(async () => {
      this.session.set(await firstValueFrom(this.http.post<Session>(`${this.base}/session`, {}, { headers: { "X-paprika": "1", Authorization: `Bearer ${token}` } })));
      await this.load(); await this.loadRetention(); this.refreshed.emit();
    });
  }
  async signOut(): Promise<void> {
    await this.run(async () => {
      await firstValueFrom(this.http.delete(`${this.base}/session`, { headers: { "X-paprika": "1" } }));
      if (this.link) {
        this.selected.emit(null);
        this.nextReview.set(""); this.result.set(""); this.expired.set(false);
        clearTimeout(this.leaseTimer);
      }
      this.clearTeam(); this.session.set(null); this.refreshed.emit();
    });
    await this.refresh();
  }
  async change(task: ReviewTask, action: "claim" | "renew" | "release"): Promise<void> {
    await this.run(async () => {
      const updated = await firstValueFrom(this.http.post<ReviewTask>(`${this.base}/tasks/${encodeURIComponent(task.id)}/${action}`,
        { revision: task.revision, leaseSeconds: this.link ? undefined : this.leaseSeconds }, { headers: { "X-paprika": "1" } }));
      if (this.link) {
        if (updated.id !== task.id || updated.packetId !== this.link.packetId || updated.packetRevision !== this.link.revision)
          throw new Error("Review changed. Refresh before continuing.");
        this.showTask(updated);
        return;
      }
      await this.load();
    });
  }
  async openReview(): Promise<void> {
    await this.run(async () => {
      await firstValueFrom(this.http.post(`${this.base}/tasks/open`, { packetId: this.packetId, revision: this.revision }, { headers: { "X-paprika": "1" } }));
      this.filters = initialFilters(); this.page = 1; this.showAll = false;
      await this.load();
    });
  }
  async schedule(task: ReviewTask): Promise<void> {
    await this.run(async () => {
      const draft = this.drafts.get(task.id);
      if (!draft || draft.revision !== task.revision) throw new Error("Task changed. Refresh before continuing.");
      if (draft.priority === null || !Number.isInteger(draft.priority) || draft.priority < 0 || draft.priority > 100)
        throw new Error("Choose a whole-number priority between 0 and 100.");
      const due = new Date(draft.due);
      if (!Number.isFinite(due.getTime()) || localMinute(due) !== draft.due)
        throw new Error("Choose a valid local due date and time.");
      // Preserve sub-minute precision and the original offset when only priority changes.
      const dueAt = draft.due === localMinute(new Date(task.dueAt)) ? task.dueAt : due.toISOString();
      await firstValueFrom(this.http.put(`${this.base}/tasks/${encodeURIComponent(task.id)}/schedule`,
        { revision: task.revision, priority: draft.priority, dueAt }, { headers: { "X-paprika": "1" } }));
      await this.load();
    });
  }
  confirmArchive(candidate: Candidate, checked: boolean): void {
    this.clearConfirmations();
    if (checked) this.archiveTarget = { packetId: candidate.packetId, revision: candidate.revision };
  }
  canArchive(candidate: Candidate): boolean {
    return !!this.retention()?.policy.executionEnabled && candidate.eligible
      && this.archiveTarget?.packetId === candidate.packetId && this.archiveTarget.revision === candidate.revision;
  }
  async archive(candidate: Candidate): Promise<void> {
    if (!this.canArchive(candidate)) return;
    await this.run(async () => {
      await firstValueFrom(this.http.post(`${this.base}/retention/execute`, { packetId: candidate.packetId, revision: candidate.revision, confirmArchive: true }, { headers: { "X-paprika": "1" } }));
      await this.load(); await this.loadRetention(); this.refreshed.emit();
    });
  }
  async previewPurge({ packetId, revision }: Candidate): Promise<void> {
    await this.run(async () => {
      const generation = this.previewGeneration;
      const plan = await firstValueFrom(this.http.get<PurgePlan>(`${this.base}/retention/${encodeURIComponent(packetId)}/purge-plan`));
      if (generation !== this.previewGeneration) return;
      if (plan.packetId !== packetId) throw new Error("Packet changed. Refresh before continuing.");
      this.plan.set({ ...plan, revision, confirmed: false });
    });
  }
  previewFor(candidate: Candidate): PurgePreview | null {
    const plan = this.plan();
    return plan?.packetId === candidate.packetId && plan.revision === candidate.revision ? plan : null;
  }
  canPurge(candidate: Candidate): boolean {
    const preview = this.previewFor(candidate);
    return !!this.retention()?.policy.executionEnabled && !!preview?.eligible && preview.confirmed;
  }
  async purge(candidate: Candidate): Promise<void> {
    if (!this.canPurge(candidate)) return;
    await this.run(async () => {
      await firstValueFrom(this.http.post(`${this.base}/retention/purge`, { packetId: candidate.packetId, revision: candidate.revision, confirmPermanentDeletion: true }, { headers: { "X-paprika": "1" } }));
      await this.load(); await this.loadRetention(); this.refreshed.emit();
    });
  }
  private async run(action: () => Promise<unknown>, preserveError = false): Promise<void> {
    if (this.busy()) return;
    this.clearConfirmations();
    this.busy.set(true);
    if (!preserveError) this.error.set("");
    try { await action(); }
    catch (error) {
      if (!this.link && error instanceof HttpErrorResponse) {
        if (this.session()?.authenticated === false && error.status === 401) {
          this.clearTeam();
        } else if ([401, 403, 404].includes(error.status) || error.url?.endsWith('/session')) {
          this.clearTeam();
          this.session.set(null);
        } else if (error.url?.includes('/worklist') || error.url?.includes('/tasks/')) {
          // Hide stale actions now; reconcile drafts against fresh revisions on reload.
          this.queue.set(null); this.tasks.set([]);
        }
      }
      if (this.link && this.tasks().length) {
        this.tasks.set([]);
        clearTimeout(this.leaseTimer);
        this.expired.set(false);
      }
      if (this.link && error instanceof HttpErrorResponse) {
        const message = error.status === 401 ? "Sign in again to access this review."
          : error.status === 403 ? "Access forbidden for this review."
          : error.status === 404 ? "Review unavailable. It may be archived, missing or outside your access."
          : error.status === 409 ? "The task, claim or revision changed."
          : "Could not confirm review access.";
        this.error.set(`${message} ${this.editing ? 'Copy any unsaved edits first. ' : ''}Refresh to retry.`);
      } else this.error.set(error instanceof HttpErrorResponse ? error.error?.error ?? `Operation failed (${error.status}). Refresh before retrying.` : error instanceof Error ? error.message : "Operation failed.");
    }
    finally {
      this.busy.set(false);
      if (this.selectionChanged) {
        this.selectionChanged = false;
        if (this.session()?.authenticated && !this.destroy.destroyed) this.filter();
      } else if (this.retentionPending && this.canPreviewRetention()) {
        await this.run(() => this.loadRetention(), true);
      }
    }
  }
}

import { Component, DestroyRef, EventEmitter, Input, OnChanges, OnInit, Output, inject, signal } from "@angular/core";
import { DatePipe } from "@angular/common";
import { FormsModule } from "@angular/forms";
import { HttpClient, HttpErrorResponse } from "@angular/common/http";
import { firstValueFrom } from "rxjs";
import type { Packet } from "./models";
import { ReviewLink, reviewUrl } from "./reviewer-link";

interface Identity { name: string; roles: string[]; workflows: string[]; administrator: boolean; }
export interface Session { mode: string; authenticated: boolean; identity: Identity | null; }
interface TaskEvent { at: string; actor: string; action: string; revision: number; outcome: string | null; }
export interface ReviewTask { id: string; packetId: string; workflowId: string; packetRevision: number; revision: number; state: string; priority: number; createdAt: string; dueAt: string; claimedBy: string | null; leaseUntil: string | null; outcome: string | null; history: TaskEvent[]; }
interface Stats { total: number; available: number; claimed: number; completed: number; overdue: number; }
interface Candidate { packetId: string; revision: number; eligible: boolean; reasons: string[]; }
interface Retention { policy: { minimumAgeDays: number; executionEnabled: boolean }; executionMode: string; candidates: Candidate[]; }
interface PurgePlan { packetId: string; eligible: boolean; blockers: string[]; }
interface PurgePreview extends PurgePlan { revision: number; confirmed: boolean; }
interface ScheduleDraft { revision: number; priority: number | null; due: string; }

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
    this.destroy.onDestroy(() => clearTimeout(this.leaseTimer));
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
  tasks = signal<ReviewTask[]>([]);
  stats = signal<Stats | null>(null);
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

  ngOnChanges(): void { this.clearConfirmations(); }

  private clearConfirmations(): void {
    this.previewGeneration++;
    this.archiveTarget = null;
    this.plan.set(null);
  }

  administrator(): boolean { return this.session()?.identity?.administrator ?? false; }
  canReview(): boolean { return this.administrator() || (this.session()?.identity?.roles.includes("reviewer") ?? false); }
  visibleTasks(): ReviewTask[] { return this.tasks().filter(t => this.showAll || t.packetId === this.packetId); }
  owned(task: ReviewTask): boolean { return task.state === "claimed" && task.claimedBy === this.session()?.identity?.name; }
  async ngOnInit(): Promise<void> { await this.refresh(); }
  reload(): void {
    if (this.link) window.location.reload();
    else void this.refresh();
  }
  async refresh(): Promise<void> {
    await this.run(async () => {
      const session = await firstValueFrom(this.http.get<Session>(`${this.base}/session`));
      if (!session.authenticated || !session.identity?.administrator || session.identity.name !== this.session()?.identity?.name) {
        this.drafts.clear();
        this.retention.set(null);
      }
      this.session.set(session);
      if (!session.authenticated) { this.tasks.set([]); this.stats.set(null); this.retention.set(null); return; }
      await this.load();
    });
  }
  private async load(): Promise<void> {
    if (this.link) return this.loadLinked(this.link);
    const [tasks, stats] = await Promise.all([
      firstValueFrom(this.http.get<ReviewTask[]>(`${this.base}/tasks`)),
      firstValueFrom(this.http.get<Stats>(`${this.base}/stats`)),
    ]);
    const drafts = new Map<string, ScheduleDraft>();
    if (this.administrator()) {
      for (const task of tasks) {
        if (task.state !== "available" && task.state !== "claimed") continue;
        const current = this.drafts.get(task.id);
        drafts.set(task.id, current?.revision === task.revision ? current : {
          revision: task.revision, priority: task.priority, due: localMinute(new Date(task.dueAt)),
        });
      }
    }
    this.drafts = drafts;
    this.tasks.set(tasks); this.stats.set(stats);
    if (this.administrator()) this.retention.set(await firstValueFrom(this.http.get<Retention>(`${this.base}/retention`)));
  }
  async signIn(): Promise<void> {
    const token = this.token;
    this.token = "";
    await this.run(async () => {
      this.session.set(await firstValueFrom(this.http.post<Session>(`${this.base}/session`, {}, { headers: { "X-paprika": "1", Authorization: `Bearer ${token}` } })));
      await this.load(); this.refreshed.emit();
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
      this.drafts.clear();
      this.session.set(null); this.tasks.set([]); this.stats.set(null); this.retention.set(null); this.refreshed.emit();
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
      await this.load(); this.refreshed.emit();
    });
  }
  async openReview(): Promise<void> {
    await this.run(async () => {
      await firstValueFrom(this.http.post(`${this.base}/tasks/open`, { packetId: this.packetId, revision: this.revision }, { headers: { "X-paprika": "1" } }));
      await this.load(); this.refreshed.emit();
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
      await this.load(); this.refreshed.emit();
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
      await this.load(); this.refreshed.emit();
    });
  }
  private async run(action: () => Promise<unknown>): Promise<void> {
    if (this.busy()) return;
    this.clearConfirmations();
    this.busy.set(true); this.error.set("");
    try { await action(); }
    catch (error) {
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
    finally { this.busy.set(false); }
  }
}

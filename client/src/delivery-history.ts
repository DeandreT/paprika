import { Component, DestroyRef, effect, inject, Injectable, input, output, signal } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { DatePipe } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { firstValueFrom } from 'rxjs';

interface Delivery {
  id: string; packetId: string; revision: number; connectorId: string; createdAt: string;
  contentHash: string; attempts: number; status: string; error: string | null;
  transportAcknowledged: boolean; businessStatus: string; receiptId: string | null;
  requestedBy: string | null; receiptRecordedBy: string | null;
}
const labels = {
  queued: 'Queued', retryScheduled: 'Attempt failed · automatic retry scheduled',
  failed: 'Attempt failed · stopped', manualRetry: 'Manually requeued',
  transportAck: 'Transport acknowledged', receipt: 'Business receipt recorded',
};
interface DeliveryEvent {
  sequence: number; kind: keyof typeof labels; at: string; attempts: number;
  startedAt: string | null; nextAttemptAt: string | null; backoffSeconds: number | null;
  reason: string | null; actor: string | null; businessStatus: string | null;
}
interface HistoryPage {
  delivery: Delivery; events: DeliveryEvent[]; nextBefore: number | null;
  legacy: boolean; nextAttemptAt: string | null;
}
const base = '/api/connectors/deliveries';

// Packet navigation destroys the panel. Keep only in-flight work in the app injector,
// never a job snapshot: a returning panel must read the ledger with current access.
@Injectable({ providedIn: 'root' })
class DeliveryWrites {
  private http = inject(HttpClient);
  private pending = new Map<string, Promise<void>>();

  forPacket(packetId: string) {
    if (!packetId) return [...this.pending.values()];
    const write = this.pending.get(packetId);
    return write ? [write] : [];
  }

  submit(job: Delivery, action: 'retry' | 'receipt', body: object) {
    if (this.pending.has(job.packetId)) throw new Error('Delivery update already pending.');
    const write = firstValueFrom(this.http.post<void>(`${base}/${encodeURIComponent(job.id)}/${action}`, body,
      { headers: { 'X-paprika': '1' } }))
      .finally(() => this.pending.delete(job.packetId));
    this.pending.set(job.packetId, write);
    return write;
  }
}

@Component({
  selector: 'app-delivery-history', standalone: true, imports: [DatePipe, FormsModule],
  templateUrl: './delivery-history.html', styleUrl: './delivery-history.css',
})
export class DeliveryHistoryComponent {
  packetId = input.required<string>();
  revision = input.required<number>();
  refreshToken = input(0);
  refreshed = output<void>();
  readonly labels = labels;
  jobs = signal<Delivery[]>([]);
  history = signal<HistoryPage | null>(null);
  busy = signal(false);
  error = signal('');
  receiptIds: Partial<Record<string, string>> = {};
  results: Partial<Record<string, string>> = {};
  private http = inject(HttpClient);
  private writes = inject(DeliveryWrites);
  private generation = 0;
  private activeWrite?: () => boolean;

  constructor() {
    inject(DestroyRef).onDestroy(() => { ++this.generation; });
    effect(() => {
      this.packetId(); this.revision(); this.refreshToken();
      // A parent refresh must not replace an in-flight write with a pre-commit snapshot.
      if (this.activeWrite?.()) return;
      this.jobs.set([]);
      this.history.set(null);
      this.receiptIds = {}; this.results = {};
      void this.refresh();
    });
  }

  private async run(action: (current: () => boolean) => Promise<void>, write = false) {
    const generation = ++this.generation;
    const packet = this.packetId(), revision = this.revision(), token = this.refreshToken();
    const current = () => generation === this.generation && packet === this.packetId()
      && revision === this.revision() && (write || token === this.refreshToken());
    if (write) this.activeWrite = current;
    this.busy.set(true); this.error.set('');
    try {
      await action(current);
      if (write && current()) {
        // Coalesce same-scope refreshes and include any other jobs queued meanwhile.
        let loadedToken = token;
        while (current() && loadedToken !== this.refreshToken()) {
          loadedToken = this.refreshToken();
          await this.loadJobs(current);
        }
        if (current()) this.refreshed.emit();
      }
    } catch {
      if (current()) {
        // An uncertain write may have committed. Never offer actions on its old snapshot.
        if (write) { this.jobs.set([]); this.history.set(null); }
        this.error.set('Could not confirm delivery information. Refresh before retrying and check access or approval.');
      }
    } finally {
      if (this.activeWrite === current) this.activeWrite = undefined;
      if (current()) this.busy.set(false);
    }
  }

  refresh() {
    const pending = this.writes.forPacket(this.packetId());
    if (!pending.length) return this.run(current => this.loadJobs(current));
    // Rejoin the mutation independently of the original panel's read generation.
    return this.run(async current => {
      await Promise.all(pending);
      if (current()) await this.loadJobs(current);
    }, true);
  }

  private async loadJobs(current: () => boolean) {
    const packetId = this.packetId();
    const jobs = await firstValueFrom(this.http.get<Delivery[]>(base, packetId ? { params: { packetId } } : {}));
    if (!current()) return;
    this.jobs.set(jobs.filter(job => !packetId || job.packetId === packetId));
    this.history.set(null);
  }

  show(job: Delivery, older = false) {
    return this.run(current => this.load(job, current, older));
  }

  private async load(job: Delivery, current: () => boolean, older = false) {
    const previous = older ? this.history() : null;
    if (!older) this.history.set(null);
    const url = `${base}/${encodeURIComponent(job.id)}/history`;
    const page = await firstValueFrom(this.http.get<HistoryPage>(url,
      previous?.nextBefore ? { params: { before: previous.nextBefore } } : {}));
    if (!current()) return;
    const delivery = page.delivery;
    if (delivery.id !== job.id || delivery.packetId !== job.packetId || delivery.revision !== job.revision)
      throw new Error('Delivery changed.');
    if (previous) {
      // Keep the snapshot stable when paging past concurrent, newer events.
      this.history.set({ ...previous, events: [...previous.events, ...page.events], nextBefore: page.nextBefore });
    } else {
      this.jobs.update(jobs => jobs.map(item => item.id === job.id ? delivery : item));
      this.history.set(page);
    }
  }

  submit(job: Delivery, action: 'retry' | 'receipt') {
    if (this.busy() || !this.jobs().includes(job)) return;
    const body = action === 'retry' ? {} : { businessStatus: this.results[job.id], receiptId: this.receiptIds[job.id] };
    return this.run(async current => {
      await this.writes.submit(job, action, body);
      if (current()) await this.load(job, current);
    }, true);
  }
}

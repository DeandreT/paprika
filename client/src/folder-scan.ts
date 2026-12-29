import { Component, effect, inject, input, output, signal } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { FormsModule } from '@angular/forms';
import { firstValueFrom } from 'rxjs';

interface Selection {
  workflowId: string | null;
  workflowVersion: number | null;
  testRun: boolean;
  workflowRevision?: number | null;
}
interface Scan {
  scanId: string | null;
  generation: number;
  active: boolean;
  blockedReason: string | null;
  selection: Selection | null;
  counts: Record<'total' | 'unsupported' | 'remaining' | 'imported' | 'duplicate' | 'rejected' | 'changed' | 'unavailable', number>;
  page: number;
  matches: number;
  results: { ordinal: number; name: string; status: string; error: string | null; packetId: string | null }[];
}

@Component({
  selector: 'app-folder-scan', standalone: true, imports: [FormsModule],
  templateUrl: './folder-scan.html', styleUrl: './folder-scan.css',
})
export class FolderScan {
  connectorId = input.required<string>();
  refreshed = output<void>();
  private http = inject(HttpClient);
  private sequence = 0;
  scan = signal<Scan | null>(null);
  busy = signal(false);
  error = signal('');
  issues = signal(false);
  confirming = signal(false);
  mode = 'default';
  workflowId = '';
  version: number | null = null;
  revision: number | null = null;

  constructor() {
    effect(() => {
      this.scan.set(null);
      void this.load();
    });
  }

  private url() { return `/api/connectors/${encodeURIComponent(this.connectorId())}/folder-scan`; }

  load(page = 1, errorsOnly = false) {
    return this.request(firstValueFrom(this.http.get<Scan>(this.url(), { params: { page, errorsOnly } })), errorsOnly);
  }

  apply(action: 'start' | 'next' | 'retryUnavailable' | 'finish') {
    const current = this.scan();
    if (!current || this.busy()) return;
    const { scanId, generation } = current;
    const selection = action === 'start' && this.mode !== 'default' ? {
      workflowId: this.workflowId.trim(), workflowVersion: this.version,
      testRun: this.mode === 'draft', workflowRevision: this.mode === 'draft' ? this.revision : null,
    } : undefined;
    return this.request(firstValueFrom(this.http.post<Scan>(this.url(),
      { action, scanId, generation, selection }, { headers: { 'X-paprika': '1' } })), false,
      action === 'next' || action === 'retryUnavailable');
  }

  private async request(pending: Promise<Scan>, issues: boolean, refresh = false) {
    const sequence = ++this.sequence;
    this.busy.set(true);
    this.error.set('');
    this.confirming.set(false);
    try {
      const scan = await pending;
      if (sequence !== this.sequence) return;
      if (!scan.selection && scan.scanId) {
        this.mode = 'default';
        this.workflowId = '';
        this.version = null;
        this.revision = null;
      } else if (!scan.active && scan.selection) {
        const selection = scan.selection;
        this.mode = selection.testRun ? 'draft' : selection.workflowId ? 'published' : 'default';
        this.workflowId = selection.workflowId ?? '';
        this.version = selection.workflowVersion;
        this.revision = selection.workflowRevision ?? null;
      }
      this.scan.set(scan);
      this.issues.set(issues);
      if (refresh) this.refreshed.emit();
    } catch (e: unknown) {
      if (sequence !== this.sequence) return;
      const message = (e as { error?: { error?: string } }).error?.error;
      this.scan.set(null);
      this.error.set((message || 'Could not confirm scan status.') + ' Refresh the scan before continuing.');
    } finally {
      if (sequence === this.sequence) this.busy.set(false);
    }
  }
}

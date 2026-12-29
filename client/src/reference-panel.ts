import { Component, effect, inject, input, output, signal } from '@angular/core';
import { HttpClient, HttpHeaders } from '@angular/common/http';
import { FormsModule } from '@angular/forms';
import { firstValueFrom } from 'rxjs';
import { DeliveryHistoryComponent } from './delivery-history';
import { FolderScan } from './folder-scan';

interface Entry { reference: string; recordId: string; label: string; }
interface Dataset { id: string; version: number; name: string; synthetic: boolean; hash: string; entries: Entry[]; }
export interface ReferenceResult { packetId: string; revision: number; documentId: string; reference: string; status: string; matches: Entry[]; provenance: string; datasetHash: string; synthetic: boolean; resultHash: string; candidateReferences: string[] | null; }
interface Connector { id: string; kind: string; configured: boolean; requiresIdempotentReceiver: boolean; }

@Component({
  selector: 'app-reference-panel', standalone: true,
  imports: [FormsModule, FolderScan, DeliveryHistoryComponent],
  templateUrl: './reference-panel.html', styleUrl: './reference-panel.css',
})
export class ReferencePanelComponent {
  packetId = input(''); revision = input(0); refreshed = output<void>();
  private http = inject(HttpClient); private headers = new HttpHeaders({ 'X-paprika': '1' });
  datasets = signal<Dataset[]>([]); results = signal<ReferenceResult[]>([]); connectors = signal<Connector[]>([]);
  deliveryRefresh = signal(0);
  busy = signal(false); error = signal(''); notice = signal('');
  datasetId = ''; datasetName = ''; synthetic = true; entriesJson = '[{"reference":"SYNTHETIC-100","recordId":"example-1","label":"Synthetic example"}]';
  constructor() { effect(() => { const id=this.packetId(); this.revision(); void this.refresh(id); }); }
  private async run(action: () => Promise<void>) { if(this.busy()) return; this.busy.set(true); this.error.set(''); this.notice.set(''); try { await action(); this.refreshed.emit(); } catch(e: unknown) { const error=e as { error?: { error?: string }; message?: string }; this.error.set(error.error?.error || error.message || 'Request failed.'); } finally { this.busy.set(false); } }
  private generation = 0;
  releaseBlocker = signal<string | null>(null);
  async refresh(id = this.packetId()) {
    const revision = this.revision(), generation = ++this.generation;
    this.deliveryRefresh.update(token => token + 1);
    this.results.set([]);
    this.releaseBlocker.set('unconfirmed');
    this.error.set('');
    try {
      const [datasets,connectors,results] = await Promise.all([
        firstValueFrom(this.http.get<Dataset[]>('/api/references/datasets')).catch(() => [] as Dataset[]),
        firstValueFrom(this.http.get<Connector[]>('/api/connectors/')).catch(() => [] as Connector[]),
        id ? firstValueFrom(this.http.get<{ packetId: string; revision: number; results: ReferenceResult[]; releaseBlocker: string | null }>(
          '/api/references/packets/'+encodeURIComponent(id)+'/review', { params: { revision } },
        )) : Promise.resolve(null),
      ]);
      if (generation !== this.generation || id !== this.packetId() || revision !== this.revision()) return;
      if (results && (results.packetId !== id || results.revision !== revision)) throw new Error('Revision changed.');
      this.datasets.set(datasets);this.connectors.set(connectors);
      this.releaseBlocker.set(results?.releaseBlocker ?? null);
      this.results.set(results?.results.filter(r => r.packetId === id && r.revision === revision) ?? []);
    } catch {
      if (generation === this.generation) this.error.set('Could not confirm current reference checks. Refresh the packet and check access.');
    }
  }
  createDataset() { return this.run(async()=> { const entries: unknown=JSON.parse(this.entriesJson); if(!Array.isArray(entries))throw new Error('Entries must be a JSON array.'); await firstValueFrom(this.http.post('/api/references/datasets',{id:this.datasetId,name:this.datasetName,synthetic:this.synthetic,entries},{headers:this.headers})); await this.refresh();this.notice.set('Immutable dataset version created. Pin its ID, version and hash in a workflow reference policy.'); }); }
  lookup() { const packetId=this.packetId(),revision=this.revision(); return this.run(async()=>{await firstValueFrom(this.http.post('/api/references/packets/'+encodeURIComponent(packetId)+'/lookup',{packetId,revision},{headers:this.headers}));await this.refresh();}); }
  verify(result: ReferenceResult, recordId: string) { return this.run(async()=>{await firstValueFrom(this.http.post('/api/references/packets/'+encodeURIComponent(result.packetId)+'/verify',{packetId:result.packetId,revision:result.revision,documentId:result.documentId,resultHash:result.resultHash,recordId},{headers:this.headers}));await this.refresh();}); }
  deliver(connector: Connector) {
    const packetId = this.packetId(), revision = this.revision();
    return this.run(async () => {
      await firstValueFrom(this.http.post(
        `/api/connectors/${encodeURIComponent(connector.id)}/packets/${encodeURIComponent(packetId)}/deliveries`,
        { packetId, revision }, { headers: this.headers },
      ));
      await this.refresh();
    });
  }
}

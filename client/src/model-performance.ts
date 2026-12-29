import { Component, EventEmitter, Input, OnChanges, OnDestroy, Output, inject, signal } from "@angular/core";
import { HttpClient, HttpErrorResponse } from "@angular/common/http";
import { DatePipe, PercentPipe } from "@angular/common";
import { FormsModule } from "@angular/forms";
import { forkJoin, Subscription } from "rxjs";

interface Version { id: string; name: string; hash: string }
interface Cell { actual: string; predicted: string; count: number; eligible: number }
interface Report {
  id: string; hash: string; createdAt: string; datasetSnapshotHash: string | null;
  synthetic: boolean; trainingExamples: number; labels: string[]; needsReevaluation: boolean;
  evaluation: { threshold: number; examples: number; correct: number; accuracy: number | null; errorUpperBound: number | null };
  heldOut: { total: number; correct: number; cells: Cell[] } | null;
  outcomes: {
    sampleLimit: number; truncated: boolean; attributedRuns: number; syntheticRuns: number;
    unverifiedRuns: number; manualOnly: number; automationEnabled: number; automaticRoutes: number;
    missingRoutes: number; reviewedPages: number; correctedPages: number; incompleteReviews: number;
  };
}

function breakdown(report: Report) {
  const rows = new Map<string, { label: string; actual: number; predicted: number; correct: number; cells: Map<string, number> }>();
  function row(label: string) {
    if (!rows.has(label)) rows.set(label, { label, actual: 0, predicted: 0, correct: 0, cells: new Map() });
    return rows.get(label)!;
  }
  for (const label of [...report.labels, "unknown"]) row(label);
  for (const cell of report.heldOut?.cells ?? []) {
    const actual = row(cell.actual);
    actual.cells.set(cell.predicted, cell.count);
    actual.actual += cell.count;
    row(cell.predicted).predicted += cell.count;
    if (cell.actual === cell.predicted) actual.correct += cell.count;
  }
  return { ...report, rows: [...rows.values()] };
}

@Component({
  selector: "app-model-performance", standalone: true, imports: [FormsModule, DatePipe, PercentPipe],
  templateUrl: "./model-performance.html", styleUrl: "./model-performance.css",
})
export class ModelPerformanceComponent implements OnChanges, OnDestroy {
  @Input({ required: true }) models: Version[] = [];
  @Output() denied = new EventEmitter<void>();
  private http = inject(HttpClient);
  private request?: Subscription;
  open = false;
  primary = "";
  comparison = "";
  reports = signal<ReturnType<typeof breakdown>[]>([]);
  loading = signal(false);
  error = signal("");
  private percent = new Intl.NumberFormat("en", { style: "percent", maximumFractionDigits: 1 });
  rate(n: number, d: number) { return d ? `${this.percent.format(n / d)} (${n}/${d})` : "Unavailable (no sample)"; }

  ngOnChanges() {
    if (!this.models.some(m => m.id === this.primary)) this.primary = "";
    if (!this.models.some(m => m.id === this.comparison)) this.comparison = "";
    this.load();
  }
  ngOnDestroy() { this.request?.unsubscribe(); }
  toggle(event: Event) {
    this.open = (event.target as HTMLDetailsElement).open;
    this.load();
  }
  load() {
    this.request?.unsubscribe();
    this.reports.set([]); this.error.set(""); this.loading.set(false);
    if (!this.open || !this.primary) return;
    if (this.comparison === this.primary) this.comparison = "";
    const ids = [this.primary, this.comparison].filter(Boolean);
    this.loading.set(true);
    this.request = forkJoin(ids.map(id => this.http.get<Report>(`/api/training/models/${encodeURIComponent(id)}/performance`))).subscribe({
      next: reports => {
        this.loading.set(false);
        if (reports.some((r, i) => r.id !== ids[i] || !this.models.some(m => m.id === r.id && m.hash === r.hash))) {
          this.error.set("Model versions changed. Refresh quality and models, then select again.");
          return;
        }
        this.reports.set(reports.map(breakdown));
      },
      error: (e: HttpErrorResponse) => {
        this.loading.set(false);
        if (e.status === 401 || e.status === 403) this.denied.emit();
        else this.error.set(e.status === 404 ? "Model report unavailable. Refresh quality and models to check retained versions." : "Could not load performance. Refresh results to try again.");
      },
    });
  }
}

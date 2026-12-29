import { Component, computed, input, model, output } from '@angular/core';
import { MatButtonModule } from '@angular/material/button';
import type { Packet } from './models';

interface Decision { revision: number; reason: string; actor: string; at: string; }
export interface Clarification { hold: Decision; resolution?: Decision | null; }
export interface ClarificationChange { action: 'hold' | 'resolve'; reason: string; }

@Component({
  selector: 'app-clarification-panel',
  standalone: true,
  imports: [MatButtonModule],
  styles: `
    section { padding: 12px; border: 1px solid currentColor; border-radius: 8px; overflow-wrap: anywhere; }
    label { display: grid; gap: 4px; margin: 10px 0; }
    input { min-width: 0; padding: 8px; font: inherit; }
  `,
  template: `
    <section aria-label="Packet clarification">
      @if (packet().clarification; as decision) {
        <strong>{{ pending() ? 'On hold — approval blocked' : 'Clarification resolved' }}</strong>
        <p>Held by {{ decision.hold.actor }} at revision {{ decision.hold.revision }}: {{ decision.hold.reason }}</p>
        @if (decision.resolution; as resolution) {
          <p>Resolved by {{ resolution.actor }} at revision {{ resolution.revision }}: {{ resolution.reason }}</p>
        }
      }
      <details [open]="pending()">
        <summary>{{ pending() ? 'Resolve this hold' : 'Request clarification' }}</summary>
        <p>Save any corrections first. This applies to the whole packet and starts a new review revision.
          {{ pending() ? 'Approval is a separate step.' : 'Any current approval will be cleared.' }}</p>
        <label>{{ pending() ? 'Resolution' : 'Reason for hold' }}
          <input #note maxlength="500" [disabled]="disabled()" [value]="reason()" (input)="reason.set(note.value)" />
        </label>
        <button mat-stroked-button type="button" [disabled]="disabled() || !reason().trim()"
          (click)="decide.emit({ action: pending() ? 'resolve' : 'hold', reason: reason().trim() })">
          {{ pending() ? 'Resolve clarification' : 'Place on hold' }}
        </button>
        @if (reason().trim()) {
          <button mat-button type="button" [disabled]="saving()" (click)="reason.set('')">Cancel clarification draft</button>
        }
      </details>
    </section>
  `,
})
export class ClarificationPanelComponent {
  packet = input.required<Packet>();
  disabled = input.required<boolean>();
  decide = output<ClarificationChange>();
  pending = computed(() => !!this.packet().clarification && !this.packet().clarification?.resolution);
  saving = input.required<boolean>();
  reason = model.required<string>();
}

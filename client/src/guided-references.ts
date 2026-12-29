import { Injectable, inject, signal } from "@angular/core";
import { HttpClient, HttpErrorResponse } from "@angular/common/http";
import { firstValueFrom } from "rxjs";
import type { Packet, Document } from "./models";
import type { Session, ReviewTask } from "./operations-panel";
import type { ReferenceResult } from "./reference-panel";
import { apiError } from "./workflow-store";

const operations = "/api/operations-platform";
const headers = { "X-paprika": "1" };
const url = (packet: Packet) => "/api/references/packets/" + encodeURIComponent(packet.id);

interface ReviewVerdict {
  packetId: string;
  revision: number;
  canRelease: boolean;
  allVerified: boolean;
  releaseBlocker: "approval" | "references" | "extraction" | "clarification" | null;
  previouslyVerifiedDocumentIds: string[];
  results: ReferenceResult[];
}

export class ClaimUnavailable extends Error {}

// ValidateReview returns this exact 409 before committing any packet or reference
// mutation. Other conflicts, network errors and unconfirmed responses must not replay.
const claimRejected = (e: unknown) => e instanceof HttpErrorResponse && e.status === 409
  && e.error?.error === "Claim the current review task before changing this packet.";

@Injectable({ providedIn: "root" })
export class GuidedReferences {
  private http = inject(HttpClient);
  private packet: Packet | null = null;
  private reads = 0;
  private accessGeneration = 0;
  private session: Promise<Session | null> = Promise.resolve(null);
  verdict = signal<ReviewVerdict | null>(null);
  reading = signal(false);
  readError = signal("");
  accessMessage = signal("");

  load(packet: Packet | null) {
    const generation = ++this.accessGeneration;
    this.packet = packet;
    ++this.reads;
    this.verdict.set(null);
    this.readError.set("");
    this.reading.set(false);
    this.accessMessage.set("");
    if (!packet || !["approved", "review"].includes(packet.status)) return;
    const policy = packet.workflow?.capabilities?.reference;
    if (!policy && !packet.workflow?.capabilities?.clarifications && !packet.workflow?.capabilities?.extraction
        && !packet.workflow?.requiredIdentifierKinds.includes("shipment")) return;
    this.accessMessage.set("Checking review access…");
    this.session = this.loadAccess(packet, generation);
    if (policy) void this.refreshResults(packet);
  }

  private async loadAccess(packet: Packet, generation: number) {
    try {
      const session = await firstValueFrom(this.http.get<Session>(`${operations}/session`));
      const identity = session.identity;
      let message = "";
      if (!identity || !(identity.administrator || (identity.roles.includes("reviewer") && identity.workflows.includes(packet.workflow!.id)))) {
        message = "View only. Reviewer access is required to change this packet.";
      } else if (session.mode === "shared") {
        const tasks = await firstValueFrom(this.http.get<ReviewTask[]>(`${operations}/tasks`, { params: { packetId: packet.id } }));
        const task = tasks.find(t => t.packetRevision === packet.revision && t.packetId === packet.id);
        if (task?.state === "claimed" && task.claimedBy !== identity.name)
          message = `Claimed by ${task.claimedBy}. Refresh after the claim is released.`;
      }
      if (generation === this.accessGeneration) this.accessMessage.set(message);
      return session;
    } catch (error) {
      if (generation === this.accessGeneration) this.accessMessage.set(apiError(error, "Could not check review access. Refresh to retry."));
      return null;
    }
  }

  private denyClaim(packet: Packet, message: string): never {
    if (this.packet === packet) this.accessMessage.set(message);
    throw new ClaimUnavailable(message);
  }

  private async claim(packet: Packet) {
    const session = await this.session;
    if (this.packet !== packet) throw new Error("Packet changed. Refresh before continuing.");
    if (!session || this.accessMessage())
      this.denyClaim(packet, this.accessMessage() || "Could not confirm review access.");
    if (session.mode !== "shared") return false;
    const open = () => firstValueFrom(this.http.post<ReviewTask>(`${operations}/tasks/open`, { packetId: packet.id, revision: packet.revision }, { headers }));
    let task = await open();
    // The lease can expire in transit. Opening again expires it on the server;
    // only claim a task the server still lists as available for this revision.
    const owned = (t: ReviewTask) => t.state === "claimed" && t.claimedBy === session.identity?.name;
    if (owned(task) && !(Date.parse(task.leaseUntil ?? "") > Date.now()))
      task = await open();
    if (task.packetId !== packet.id || task.packetRevision !== packet.revision || this.packet !== packet)
      throw new Error("Review revision changed. Refresh before continuing.");
    if (owned(task) && Date.parse(task.leaseUntil ?? "") > Date.now()) return true;
    if (owned(task)) this.denyClaim(packet, "Could not confirm the current claim. Refresh review access.");
    if (task.state !== "available") this.denyClaim(packet, `Claimed by ${task.claimedBy ?? "another reviewer"}. Refresh review access after the claim is released.`);
    try {
      await firstValueFrom(this.http.post(`${operations}/tasks/${encodeURIComponent(task.id)}/claim`, { revision: task.revision }, { headers }));
    } catch (e) {
      if (e instanceof HttpErrorResponse && e.status === 409)
        this.denyClaim(packet, "The review claim changed. Refresh review access before retrying.");
      throw e;
    }
    return true;
  }

  async withClaim<T>(packet: Packet, current: () => boolean, mutate: () => Promise<T>): Promise<T> {
    const invoke = async () => {
      if (this.packet !== packet || !current()) throw new Error("Review selection changed.");
      return mutate();
    };
    const shared = await this.claim(packet);
    try {
      return await invoke();
    } catch (e) {
      if (!shared || !claimRejected(e) || this.packet !== packet || !current()) throw e;
    }
    // The first write was rejected before mutation. Open at the original packet
    // revision, respect intervening owners and try once with the same draft.
    await this.claim(packet);
    try {
      return await invoke();
    } catch (e) {
      if (claimRejected(e)) this.denyClaim(packet, "The renewed claim ended before the change was saved. Refresh review access.");
      throw e;
    }
  }

  async refreshResults(packet: Packet) {
    if (this.packet !== packet) return;
    const read = ++this.reads;
    this.verdict.set(null);
    this.readError.set("");
    this.reading.set(true);
    try {
      const verdict = await firstValueFrom(this.http.get<ReviewVerdict>(url(packet) + "/review", { params: { revision: packet.revision } }));
      if (verdict.packetId !== packet.id || verdict.revision !== packet.revision)
        throw new Error("Packet revision changed.");
      if (this.packet === packet && this.reads === read) this.verdict.set(verdict);
    } catch (error) {
      if (this.packet === packet && this.reads === read) this.readError.set(apiError(error, "Could not load reference checks."));
    } finally {
      if (this.reads === read) this.reading.set(false);
    }
  }

  result(packet: Packet, doc: Document) {
    const saved = packet.documents.find(d => d.id === doc.id);
    if (!saved || saved.type !== doc.type || saved.businessReference !== doc.businessReference
        || saved.pageIds.length !== doc.pageIds.length || saved.pageIds.some((id, i) => doc.pageIds[i] !== id)) return undefined;
    return this.verdict()?.results.find(r => r.packetId === packet.id && r.revision === packet.revision && r.documentId === doc.id
      && (r.status !== "verified" || !!doc.businessReference.trim())
      && (r.reference === doc.businessReference || (!doc.businessReference && r.candidateReferences?.includes(r.reference))));
  }

  async lookup(packet: Packet, doc: Document) {
    const rows = await firstValueFrom(this.http.post<ReferenceResult[]>(url(packet) + "/lookup",
      { packetId: packet.id, revision: packet.revision, documentId: doc.id }, { headers }));
    if (!rows.some(r => r.packetId === packet.id && r.revision === packet.revision && r.documentId === doc.id && r.reference === doc.businessReference))
      throw new Error("Could not confirm the lookup for this document.");
    await this.refreshResults(packet);
  }

  async verify(packet: Packet, result: ReferenceResult, recordId: string) {
    const row = await firstValueFrom(this.http.post<ReferenceResult>(url(packet) + "/verify", {
      packetId: packet.id, revision: packet.revision, documentId: result.documentId, resultHash: result.resultHash, recordId,
    }, { headers }));
    if (row.packetId !== packet.id || row.revision !== packet.revision || row.documentId !== result.documentId || row.reference !== result.reference
        || row.status !== "verified" || row.matches.length !== 1 || row.matches[0].recordId !== recordId)
      throw new Error("Could not confirm verification for the selected record.");
    await this.refreshResults(packet);
  }
}

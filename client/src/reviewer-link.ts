export interface ReviewLink { packetId: string; revision: number; }

export function reviewUrl(packetId: string, revision: number): string {
  return `/?review=${encodeURIComponent(packetId)}&revision=${revision}`;
}

// A malformed target must never fall back to the inbox or a different revision.
export function readReviewLink(query: URLSearchParams): ReviewLink | "invalid" | null {
  if (!query.has("review")) return null;
  const ids = query.getAll("review"), revisions = query.getAll("revision");
  if (ids.length !== 1 || !/^[a-f0-9]{32}$/.test(ids[0]) || revisions.length !== 1
    || !/^[1-9]\d{0,9}$/.test(revisions[0]) || Number(revisions[0]) > 2147483647) return "invalid";
  return { packetId: ids[0], revision: Number(revisions[0]) };
}

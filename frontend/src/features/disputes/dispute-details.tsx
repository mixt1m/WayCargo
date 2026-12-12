import { StatusBadge } from "@/components/ui/primitives";
import { DownloadButton } from "@/features/documents/download-button";
import { formatDateTime } from "@/lib/format";
import { defaultTimeZone } from "@/lib/time-zones";
import type { Dispute } from "./dispute-api";

export const disputeTime = (isoUtc: string) => `${formatDateTime(isoUtc, defaultTimeZone)} МСК`;
export const DisputeStatus = ({ dispute }: { dispute: Dispute }) =>
  <StatusBadge tone={dispute.resolvedAt ? "neutral" : "warning"}>{dispute.resolvedAt ? "Решён" : "Ждёт решения"}</StatusBadge>;

export function DisputeDetails({ dispute, author }: { dispute: Dispute; author: string }) {
  const { openedAt, reason, evidenceIds, resolvedAt, resolution } = dispute;
  return <div className="dispute">
    <div className="document-title"><strong>{author}</strong><DisputeStatus dispute={dispute} /></div>
    <p className="muted text-small">{disputeTime(openedAt)}</p>
    <p className="description">{reason}</p>
    {evidenceIds.length > 0 && <div className="row-actions">{evidenceIds.map((id, index) =>
      <DownloadButton key={id} id={id} label={`Файл ${index + 1}`} />)}</div>}
    {resolvedAt && <div className="resolution"><strong>Решение администратора</strong>
      <p className="muted text-small">{disputeTime(resolvedAt)}</p>
      <p className="description">{resolution}</p></div>}
  </div>;
}

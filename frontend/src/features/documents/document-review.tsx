"use client";

import { useState } from "react";
import { commandHeaders, readApiResponse } from "@/api/client";
import type { components } from "@/api/generated/waycargo-v1";
import { useDecision } from "@/api/use-decision";
import { useCursorPages } from "@/api/use-resource";
import { ConfirmDialog, Dialog } from "@/components/ui/interactive";
import { Button, Card, CursorPagination, EmptyState, ErrorState, Spinner, Table } from "@/components/ui/primitives";
import { ReasonForm } from "@/components/ui/reason-form";
import { vehicleTitle } from "@/features/fleet/vehicle-model";
import { api } from "@/session/session";
import { documentFile, purposes } from "./document-model";
import { DownloadButton } from "./download-button";

type ReviewItem = components["schemas"]["ReviewItem"];

const MAX_REASON = 500;
const messages = {
  StateConflict: "Решение уже принято или файл заменён. Очередь обновлена.",
  PreconditionFailed: "Документ изменился. Очередь обновлена.",
  NotFound: "Документа больше нет. Очередь обновлена.",
};

const loadQueue = async (cursor: string | undefined, signal: AbortSignal) =>
  readApiResponse(await api.GET("/api/v1/admin/documents", { params: { query: { cursor, limit: 20 } }, signal })).data!;

// The displayed version is sent, so a decision never applies to a file the administrator has not seen.
const decision = ({ id, version }: ReviewItem, key: string) => ({ path: { id }, header: { ...commandHeaders(key), "If-Match": `"${version}"` } });
const approve = async (item: ReviewItem, key: string) =>
  readApiResponse(await api.POST("/api/v1/admin/documents/{id}/approve", { params: decision(item, key) }));
const reject = async (item: ReviewItem, reason: string, key: string) =>
  readApiResponse(await api.POST("/api/v1/admin/documents/{id}/reject", { params: decision(item, key), body: { reason } }));

export function DocumentReview() {
  const { data, failure, reload, isFirst, onPrevious, onNext } = useCursorPages(loadQueue);
  const { busy, notice, decide, failureOf } = useDecision(reload, messages);
  const [done, setDone] = useState<string>();

  async function run(item: ReviewItem, action: string, result: string, send: (key: string) => Promise<unknown>) {
    setDone(undefined);
    if (await decide(item, action, send)) {
      setDone(`${purposes[item.purpose]}: ${result}. Владелец: ${ownerName(item)}.`);
      reload();
    }
  }

  return <div className="stack">
    {notice && <p className="notice tone-warning" role="alert">{notice}</p>}
    {done && <p className="notice tone-success" role="status">{done}</p>}
    {failure ? <Card><ErrorState title="Очередь не загрузилась"><p>{failure}</p><Button onClick={reload}>Повторить</Button></ErrorState></Card>
      : !data ? <Card className="panel"><Spinner /></Card>
      : !data.items.length ? <Card><EmptyState title={isFirst ? "Всё проверено" : "На этой странице всё проверено"}><p>Новые документы водителей появятся здесь.</p></EmptyState></Card>
      : <Card className="panel">
        <h2>Ждут проверки</h2>
        <p className="muted text-small table-note">Сначала самые старые. Водитель сможет брать грузы, когда одобрены его удостоверение и документ на машину.</p>
        <Table label="Документы на проверке">
          <thead><tr><th scope="col">Документ</th><th scope="col">Владелец</th><th scope="col">Действия</th></tr></thead>
          <tbody>{data.items.map(item => <tr key={item.id}>
            <th scope="row">{purposes[item.purpose]}<small>{documentFile(item)}</small></th>
            <td>{ownerName(item)}{item.vehicle && <small>{vehicleTitle(item.vehicle)}</small>}</td>
            <td><div className="row-actions">
              <DownloadButton id={item.id} label="Скачать" />
              <ConfirmDialog trigger={<Button>Одобрить</Button>} title="Одобрить документ?"
                description={`${purposes[item.purpose]}, владелец: ${ownerName(item)}. Отменить одобрение нельзя, оно пропадёт только после замены файла.`}
                confirmLabel="Одобрить" busy={busy} error={failureOf(item)}
                onConfirm={() => void run(item, "approve", "одобрено", key => approve(item, key))} />
              <Dialog trigger={<Button variant="secondary">Отклонить</Button>} title="Отклонить документ" description="Владелец увидит причину и сможет загрузить другой файл.">
                {/* The API takes one line of text. */}
                <ReasonForm busy={busy} failure={failureOf(item)} submitLabel="Отклонить" maxLength={MAX_REASON} onSubmit={text => {
                  const reason = text.replace(/\s+/g, " ");
                  void run(item, `reject:${reason}`, "отклонено", key => reject(item, reason, key));
                }} />
              </Dialog>
            </div></td>
          </tr>)}</tbody>
        </Table>
      </Card>}
    {(onPrevious || onNext) && <CursorPagination onPrevious={onPrevious} onNext={onNext} />}
  </div>;
}

const ownerName = (item: ReviewItem) => item.ownerName ?? "имя неизвестно";

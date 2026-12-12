"use client";

import Link from "next/link";
import { useCallback, useState, type FormEvent } from "react";
import { ArrowRight, Star } from "lucide-react";
import { readApiResponse } from "@/api/client";
import { useCursorPages, useResource } from "@/api/use-resource";
import { FormField, Textarea } from "@/components/ui/fields";
import { ConfirmDialog, Dialog } from "@/components/ui/interactive";
import { Button, Card, CursorPagination, EmptyState, ErrorState, Spinner, StatusBadge, Table } from "@/components/ui/primitives";
import { formatDateTime, formatDecimal, formatRubles, formatWindow } from "@/lib/format";
import { defaultTimeZone } from "@/lib/time-zones";
import { api } from "@/session/session";
import { approve, loadForCargo, loadRating, reject } from "./application-api";
import { applicationStates, reasonText } from "./application-model";
import { useDecision } from "./use-decision";

const loadPublishedMine = async (cursor: string | undefined, signal: AbortSignal) =>
  readApiResponse(await api.GET("/api/v1/cargo/mine", { params: { query: { state: "Published", cursor, limit: 10 } }, signal })).data!;

// The API lists applications only by cargo, so the section goes through the published ones.
export function ShipperApplications() {
  const { data, failure, reload, isFirst, onPrevious, onNext } = useCursorPages(loadPublishedMine);
  const [chosen, setChosen] = useState<{ id: string; title: string }>();
  if (failure) return <Card><ErrorState title="Грузы не загрузились"><p>{failure}</p><Button onClick={reload}>Повторить</Button></ErrorState></Card>;
  if (!data) return <Card className="panel"><Spinner /></Card>;
  return <div className="stack">
    {chosen && <p className="notice tone-success" role="status">Перевозчик для груза «{chosen.title}» выбран, заказ создан. <Link href={`/shipper/cargo/${chosen.id}`}>Открыть груз</Link></p>}
    {!data.items.length && isFirst && <Card><EmptyState title="Нет опубликованных грузов"><p>Перевозчики откликаются только на опубликованные грузы.</p>
      <Link className="button primary" href="/shipper/cargo">Мои грузы</Link></EmptyState></Card>}
    {data.items.map(({ id, title, price, pickup, delivery }) => <Card className="panel" key={id}>
      <div className="row-between"><h2><Link className="row-link" href={`/shipper/cargo/${id}`}>{title}</Link></h2><strong>{formatRubles(price)}</strong></div>
      <p className="muted text-small table-note">{pickup.locality} <ArrowRight size={12} aria-label="—" /> {delivery.locality} · погрузка {formatWindow(pickup.window, pickup.place.timeZoneId)}</p>
      <CargoApplications cargoId={id} cargoTitle={title} pendingOnly onApproved={() => { setChosen({ id, title }); reload(); }} />
    </Card>)}
    {(onPrevious || onNext) && <CursorPagination onPrevious={onPrevious} onNext={onNext} />}
  </div>;
}

export function CargoApplications({ cargoId, cargoTitle, pendingOnly, onApproved }: {
  cargoId: string; cargoTitle: string; pendingOnly?: boolean; onApproved: () => void;
}) {
  const { data, failure, reload } = useResource(useCallback((signal: AbortSignal) => loadForCargo(cargoId, signal), [cargoId]));
  const { busy, notice, decide, failureOf } = useDecision(reload);
  const items = data?.filter(item => !pendingOnly || item.state === "Pending");
  return <>
    {notice && <p className="notice tone-warning table-note" role="alert">{notice}</p>}
    {failure ? <p className="notice tone-danger" role="alert">Отклики не загрузились. {failure} <Button variant="secondary" onClick={reload}>Повторить</Button></p>
      : !items ? <Spinner />
      : !items.length ? <p className="muted">Откликов пока нет.</p>
      : <Table label={`Отклики на груз «${cargoTitle}»`}>
        <thead><tr><th scope="col">Перевозчик</th><th scope="col">Статус</th><th scope="col">Действия</th></tr></thead>
        <tbody>{items.map(item => {
          const { label, tone } = applicationStates[item.state];
          const reason = reasonText(item);
          return <tr key={item.id}>
            <th scope="row"><Rating driverId={item.driverId} /></th>
            <td><StatusBadge tone={tone}>{label}</StatusBadge>
              {item.state === "Pending" && <small>до {formatDateTime(item.expiresAt, defaultTimeZone)} МСК</small>}
              {reason && <small className="reason">{reason}</small>}</td>
            <td>{item.state === "Pending" && <div className="row-actions">
              <ConfirmDialog trigger={<Button>Принять</Button>} title="Выбрать этого перевозчика?"
                description={`Будет создан заказ за ${formatRubles(item.price)}. Остальные отклики на груз закроются. Перед этим сервер ещё раз проверит маршрут и место в машине.`}
                confirmLabel="Выбрать" busy={busy} error={failureOf(item)}
                onConfirm={() => void decide(item, "approve", key => approve(item, key)).then(done => { if (done) onApproved(); })} />
              <Dialog trigger={<Button variant="secondary">Отклонить</Button>} title="Отклонить отклик" description="Перевозчик увидит причину.">
                <RejectForm busy={busy} failure={failureOf(item)} onSubmit={reason =>
                  void decide(item, `reject:${reason}`, key => reject(item, reason, key)).then(done => { if (done) reload(); })} />
              </Dialog>
            </div>}</td>
          </tr>;
        })}</tbody>
      </Table>}
  </>;
}

// The API keeps the carrier anonymous until the order, only the rating is public.
function Rating({ driverId }: { driverId: string }) {
  const { data, failure } = useResource(useCallback((signal: AbortSignal) => loadRating(driverId, signal), [driverId]));
  if (failure) return <span className="muted">Рейтинг не загрузился</span>;
  if (!data) return <span className="muted">…</span>;
  if (!data.average) return <>Новый перевозчик<small>отзывов пока нет</small></>;
  return <><span className="rating"><Star size={16} aria-label="Рейтинг" />{formatDecimal(Number(data.average).toFixed(1))}</span><small>отзывов: {formatDecimal(data.count)}</small></>;
}

function RejectForm({ busy, failure, onSubmit }: { busy: boolean; failure?: string; onSubmit: (reason: string) => void }) {
  const [reason, setReason] = useState("");
  const [error, setError] = useState<string>();
  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const valid = !!reason.trim() && reason.trim().length <= 1000;
    setError(valid ? undefined : "Напишите причину, до 1000 символов.");
    if (valid) onSubmit(reason.trim());
  }
  return <form className="form dialog-form" onSubmit={submit} noValidate>
    <FormField id="reason" label="Причина" error={error}>
      {props => <Textarea {...props} rows={3} value={reason} onChange={event => setReason(event.target.value)} />}
    </FormField>
    {failure && <p className="notice tone-danger" role="alert">{failure}</p>}
    <Button type="submit" loading={busy}>Отклонить</Button>
  </form>;
}

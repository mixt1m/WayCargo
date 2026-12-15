"use client";

import Link from "next/link";
import { useCallback, useState } from "react";
import { ArrowRight } from "lucide-react";
import { readApiResponse } from "@/api/client";
import { useDecision } from "@/api/use-decision";
import { useCursorPages, useResource } from "@/api/use-resource";
import { ConfirmDialog, Dialog } from "@/components/ui/interactive";
import { Button, Card, CursorPagination, EmptyState, ErrorState, Spinner, StatusBadge, Table } from "@/components/ui/primitives";
import { ReasonForm } from "@/components/ui/reason-form";
import { DriverRating } from "@/features/reviews/driver-rating";
import { formatDateTime, formatRubles, formatWindow } from "@/lib/format";
import { defaultTimeZone } from "@/lib/time-zones";
import { api } from "@/session/session";
import { approve, loadForCargo, reject } from "./application-api";
import { applicationStates, decisionMessages, reasonText } from "./application-model";
import { PrimaryOffer } from "./primary-offer";

const loadPublishedMine = async (cursor: string | undefined, signal: AbortSignal) =>
  readApiResponse(await api.GET("/api/v1/cargo/mine", { params: { query: { state: "Published", cursor, limit: 10 } }, signal })).data!;

// The API lists applications only by cargo, so the section goes through the published ones.
export function ShipperApplications() {
  const { data, failure, reload, isFirst, onPrevious, onNext } = useCursorPages(loadPublishedMine);
  const [chosen, setChosen] = useState<{ orderId: string; title: string }>();
  if (failure) return <Card><ErrorState title="Грузы не загрузились"><p>{failure}</p><Button onClick={reload}>Повторить</Button></ErrorState></Card>;
  if (!data) return <Card className="panel"><Spinner /></Card>;
  return <div className="stack">
    {chosen && <p className="notice tone-success" role="status">Перевозчик для груза «{chosen.title}» выбран, заказ создан. <Link href={`/shipper/orders/${chosen.orderId}`}>Открыть заказ</Link></p>}
    {!data.items.length && isFirst && <Card><EmptyState title="Нет опубликованных грузов"><p>Перевозчики откликаются только на опубликованные грузы.</p>
      <Link className="button primary" href="/shipper/cargo">Мои грузы</Link></EmptyState></Card>}
    {data.items.map(({ id, title, price, pickup, delivery }) => <Card className="panel" key={id}>
      <div className="row-between"><h2><Link className="row-link" href={`/shipper/cargo/${id}`}>{title}</Link></h2><strong>{formatRubles(price)}</strong></div>
      <p className="muted text-small table-note">{pickup.locality} <ArrowRight size={12} aria-label="—" /> {delivery.locality} · погрузка {formatWindow(pickup.window, pickup.place.timeZoneId)}</p>
      <CargoApplications cargoId={id} cargoTitle={title} pendingOnly onApproved={orderId => { setChosen({ orderId, title }); reload(); }} />
    </Card>)}
    {(onPrevious || onNext) && <CursorPagination onPrevious={onPrevious} onNext={onNext} />}
  </div>;
}

export function CargoApplications({ cargoId, cargoTitle, pendingOnly, onApproved }: {
  cargoId: string; cargoTitle: string; pendingOnly?: boolean; onApproved: (orderId: string) => void;
}) {
  const { data, failure, reload } = useResource(useCallback((signal: AbortSignal) => loadForCargo(cargoId, signal), [cargoId]));
  const { busy, notice, decide, failureOf } = useDecision(reload, decisionMessages);
  const items = data?.filter(item => !pendingOnly || item.state === "Pending");
  return <>
    {notice && <p className="notice tone-warning table-note" role="alert">{notice}</p>}
    {failure ? <p className="notice tone-danger" role="alert">Отклики не загрузились. {failure} <Button variant="secondary" onClick={reload}>Повторить</Button></p>
      : !items ? <Spinner />
      : !items.length ? <p className="muted">Откликов пока нет.</p>
      : <Table label={`Отклики на груз «${cargoTitle}»`}>
        <thead><tr><th scope="col">Перевозчик</th><th scope="col">Условия</th><th scope="col">Статус</th><th scope="col">Действия</th></tr></thead>
        <tbody>{items.map(item => {
          const { label, tone } = applicationStates[item.state];
          const reason = reasonText(item);
          return <tr key={item.id}>
            <th scope="row"><DriverRating driverId={item.driverId} /></th>
            <td><strong>{formatRubles(item.price)}</strong>
              {item.primary ? <PrimaryOffer offer={item.primary} /> : <small>Попутный груз</small>}</td>
            <td><StatusBadge tone={tone}>{label}</StatusBadge>
              {item.state === "Pending" && <small>до {formatDateTime(item.expiresAt, defaultTimeZone)} МСК</small>}
              {reason && <small className="reason">{reason}</small>}</td>
            <td>{item.state === "Pending" && <div className="row-actions">
              <ConfirmDialog trigger={<Button>Принять</Button>} title="Выбрать этого перевозчика?"
                description={`Будет создан заказ за ${formatRubles(item.price)}.${item.primary ? " Для основного груза также создастся рейс." : ""} Остальные отклики на груз закроются. Перед этим сервер ещё раз проверит маршрут и место в машине.`}
                confirmLabel="Выбрать" busy={busy} error={failureOf(item)}
                onConfirm={() => void decide(item, "approve", key => approve(item, key)).then(orderId => { if (orderId) onApproved(orderId); })} />
              <Dialog trigger={<Button variant="secondary">Отклонить</Button>} title="Отклонить отклик" description="Перевозчик увидит причину.">
                <ReasonForm busy={busy} failure={failureOf(item)} submitLabel="Отклонить" onSubmit={reason =>
                  void decide(item, `reject:${reason}`, async key => { await reject(item, reason, key); reload(); })} />
              </Dialog>
            </div>}</td>
          </tr>;
        })}</tbody>
      </Table>}
  </>;
}

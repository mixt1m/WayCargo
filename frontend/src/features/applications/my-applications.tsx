"use client";

import Link from "next/link";
import { useState } from "react";
import { ArrowRight } from "lucide-react";
import { useDecision } from "@/api/use-decision";
import { useResource } from "@/api/use-resource";
import { ConfirmDialog, Tabs } from "@/components/ui/interactive";
import { Button, Card, CursorPagination, EmptyState, ErrorState, Spinner, StatusBadge, Table } from "@/components/ui/primitives";
import { useCargo } from "@/features/matching/use-cargo";
import { formatDateTime, formatRubles, formatWindow } from "@/lib/format";
import { defaultTimeZone, timeZoneLabel } from "@/lib/time-zones";
import { loadMine, withdraw } from "./application-api";
import { applicationStates, decisionMessages, reasonText, type Application } from "./application-model";
import { PrimaryOffer } from "./primary-offer";

const PAGE_SIZE = 20;
type Decision = ReturnType<typeof useDecision>;

export function MyApplications() {
  const { data, failure, reload } = useResource(loadMine);
  const decision = useDecision(reload, decisionMessages);
  if (failure) return <Card><ErrorState title="Отклики не загрузились"><p>{failure}</p><Button onClick={reload}>Повторить</Button></ErrorState></Card>;
  if (!data) return <Card className="panel"><Spinner /></Card>;
  const list = (items: Application[], empty: string) => items.length
    ? <ApplicationTable items={items} decision={decision} onChange={reload} />
    : <Card><EmptyState title={empty}>
      <Link className="button primary" href="/carrier/matching">Открыть грузы</Link></EmptyState></Card>;
  return <div className="stack">
    {decision.notice && <p className="notice tone-warning" role="alert">{decision.notice}</p>}
    <Tabs label="Какие отклики показать" defaultValue="all" items={[
      { value: "all", label: "Все", content: list(data, "Откликов пока нет") },
      { value: "pending", label: "Ждут ответа", content: list(data.filter(item => item.state === "Pending"), "Нет откликов без ответа") },
    ]} />
  </div>;
}

function ApplicationTable({ items, decision, onChange }: { items: Application[]; decision: Decision; onChange: () => void }) {
  const [page, setPage] = useState(0);
  const last = Math.ceil(items.length / PAGE_SIZE) - 1;
  return <Card className="panel">
    <Table label="Мои отклики">
      <thead><tr><th scope="col">Груз</th><th scope="col">Погрузка</th><th scope="col">Выгрузка</th><th scope="col">Цена</th>
        <th scope="col">Статус</th><th scope="col">Действия</th></tr></thead>
      <tbody>{items.slice(page * PAGE_SIZE, (page + 1) * PAGE_SIZE).map(item =>
        <Row key={item.id} item={item} decision={decision} onChange={onChange} />)}</tbody>
    </Table>
    {last > 0 && <CursorPagination onPrevious={page > 0 ? () => setPage(page - 1) : undefined} onNext={page < last ? () => setPage(page + 1) : undefined} />}
  </Card>;
}

function Row({ item, decision, onChange }: { item: Application; decision: Decision; onChange: () => void }) {
  const { data: cargo, failure } = useCargo(item.cargoId);
  const { label, tone } = applicationStates[item.state];
  const reason = reasonText(item);
  const when = (window: Application["pickup"], zone = defaultTimeZone) => <td>{formatWindow(window, zone)}<small>{timeZoneLabel(zone)}</small></td>;
  return <tr>
    <th scope="row"><strong>{cargo?.title ?? (failure ? "Груз больше не опубликован" : "Груз")}</strong>
      {cargo && <small>{cargo.pickup.locality} <ArrowRight size={12} aria-label="—" /> {cargo.delivery.locality}</small>}
      {item.primary ? <PrimaryOffer offer={item.primary} /> : !item.tripId && <small>Основной груз</small>}
      {item.orderId && <small><Link href={`/carrier/orders/${item.orderId}`}>Открыть заказ</Link></small>}
      {item.tripId && <small><Link href={`/carrier/trips/${item.tripId}`}>Открыть рейс</Link></small>}</th>
    {when(item.pickup, cargo?.pickupZone)}
    {when(item.delivery, cargo?.deliveryZone)}
    <td className="no-wrap"><strong>{formatRubles(item.price)}</strong></td>
    <td><StatusBadge tone={tone}>{label}</StatusBadge>
      {item.state === "Pending" && <small>до {formatDateTime(item.expiresAt, defaultTimeZone)} МСК</small>}
      {reason && <small className="reason">{reason}</small>}</td>
    <td>{item.state === "Pending" && <ConfirmDialog trigger={<Button variant="secondary">Отозвать</Button>} title="Отозвать отклик?"
      description="Отправитель больше не сможет его принять. Откликнуться снова можно из подбора." confirmLabel="Отозвать" cancelLabel="Не отзывать"
      busy={decision.busy} error={decision.failureOf(item)}
      onConfirm={() => void decision.decide(item, "withdraw", async key => { await withdraw(item, key); onChange(); })} />}</td>
  </tr>;
}

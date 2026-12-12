"use client";

import Link from "next/link";
import { useCallback, useState } from "react";
import { useResource } from "@/api/use-resource";
import { Tabs } from "@/components/ui/interactive";
import { Button, Card, CursorPagination, EmptyState, ErrorState, Spinner, StatusBadge, Table } from "@/components/ui/primitives";
import { formatDateTime, formatDecimal, formatRubles, formatWindow } from "@/lib/format";
import { defaultTimeZone, timeZoneLabel } from "@/lib/time-zones";
import { loadLoad, loadOrders } from "./order-api";
import { isOpen, orderStates, orderTitle, type Order, type OrderLoad, type Side } from "./order-model";

const PAGE_SIZE = 20;

export function OrderList({ side }: { side: Side }) {
  const { data, failure, reload } = useResource(useCallback((signal: AbortSignal) => loadOrders(side, signal), [side]));
  if (failure) return <Card><ErrorState title="Заказы не загрузились"><p>{failure}</p><Button onClick={reload}>Повторить</Button></ErrorState></Card>;
  if (!data) return <Card className="panel"><Spinner /></Card>;
  const list = (items: Order[], empty: string) => items.length ? <OrderTable items={items} side={side} />
    : <Card><EmptyState title={empty}><p>{side === "carrier" ? "Заказ появится, когда отправитель примет ваш отклик."
      : "Заказ появится, когда вы примете отклик перевозчика."}</p></EmptyState></Card>;
  return <Tabs label="Какие заказы показать" defaultValue="open" items={[
    { value: "open", label: "В работе", content: list(data.filter(isOpen), "Нет заказов в работе") },
    { value: "ended", label: "Завершённые", content: list(data.filter(item => !isOpen(item)), "Завершённых заказов нет") },
  ]} />;
}

function OrderTable({ items, side }: { items: Order[]; side: Side }) {
  const [page, setPage] = useState(0);
  const last = Math.ceil(items.length / PAGE_SIZE) - 1;
  return <Card className="panel">
    <Table label="Заказы">
      <thead><tr><th scope="col">Заказ</th><th scope="col">Погрузка</th><th scope="col">Выгрузка</th><th scope="col">Цена</th><th scope="col">Статус</th></tr></thead>
      <tbody>{items.slice(page * PAGE_SIZE, (page + 1) * PAGE_SIZE).map(item => <Row key={item.order.id} item={item} side={side} />)}</tbody>
    </Table>
    {last > 0 && <CursorPagination onPrevious={page > 0 ? () => setPage(page - 1) : undefined} onNext={page < last ? () => setPage(page + 1) : undefined} />}
  </Card>;
}

function Row({ item, side }: { item: Order; side: Side }) {
  const { data } = useResource(useCallback((signal: AbortSignal) => loadLoad(item, side, signal), [item, side]));
  const load = data?.load;
  const { label, tone } = orderStates[item.order.state];
  const when = (stop?: OrderLoad["pickup"]) => <td>{stop ? <>{formatWindow(stop.window, stop.zone)}<small>{timeZoneLabel(stop.zone)}</small></> : "—"}</td>;
  return <tr>
    <th scope="row"><Link className="row-link" href={`/${side}/orders/${item.order.id}`}>{orderTitle(item)}</Link>
      <small>от {formatDateTime(item.order.confirmedAt, defaultTimeZone)} МСК{load && ` · ${formatDecimal(load.totalMassKg)} кг`}</small></th>
    {when(load?.pickup)}
    {when(load?.delivery)}
    <td className="no-wrap"><strong>{formatRubles(item.price)}</strong></td>
    <td><StatusBadge tone={tone}>{label}</StatusBadge>{item.hasOpenDispute && <small>открыт спор</small>}</td>
  </tr>;
}

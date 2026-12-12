"use client";

import Link from "next/link";
import { useCallback } from "react";
import { ArrowRight } from "lucide-react";
import { readApiResponse } from "@/api/client";
import { useCursorPages } from "@/api/use-resource";
import { Tabs } from "@/components/ui/interactive";
import { Button, Card, CursorPagination, EmptyState, ErrorState, Spinner, StatusBadge, Table } from "@/components/ui/primitives";
import { formatDecimal, formatRubles, formatWindow } from "@/lib/format";
import { api } from "@/session/session";
import { cargoStates, type CargoState } from "./cargo-model";

const tabs: readonly { value: string; label: string; state?: CargoState }[] = [
  { value: "all", label: "Все" }, { value: "Draft", label: "Черновики", state: "Draft" },
  { value: "Published", label: "Опубликованы", state: "Published" }, { value: "Assigned", label: "В работе", state: "Assigned" },
  { value: "Completed", label: "Доставлены", state: "Completed" }, { value: "Expired", label: "Срок истёк", state: "Expired" },
  { value: "Cancelled", label: "Отменены", state: "Cancelled" },
];

export function CargoList() {
  return <Tabs label="Состояние груза" defaultValue="all"
    items={tabs.map(({ value, label, state }) => ({ value, label, content: <CargoPage state={state} /> }))} />;
}

function CargoPage({ state }: { state?: CargoState }) {
  const { data, failure, reload, isFirst, onPrevious, onNext } = useCursorPages(useCallback(async (cursor: string | undefined, signal: AbortSignal) =>
    readApiResponse(await api.GET("/api/v1/cargo/mine", { params: { query: { state, cursor, limit: 20 } }, signal })).data!, [state]));

  if (failure) return <Card><ErrorState title="Грузы не загрузились"><p>{failure}</p><Button onClick={reload}>Повторить</Button></ErrorState></Card>;
  if (!data) return <Card className="panel"><Spinner /></Card>;
  const { items } = data;
  if (!items.length && isFirst) {
    return <Card><EmptyState title={state ? "Здесь пока пусто" : "У вас пока нет грузов"}>
      {!state && <Link className="button primary" href="/shipper/cargo/new">Создать груз</Link>}
    </EmptyState></Card>;
  }

  return <Card className="panel">
    <Table label="Мои грузы">
      <thead><tr><th scope="col">Груз</th><th scope="col">Погрузка</th><th scope="col">Выгрузка</th><th scope="col">Места</th>
        <th scope="col">Цена</th><th scope="col">Статус</th></tr></thead>
      <tbody>{items.map(cargo => <tr key={cargo.id}>
        <th scope="row"><Link className="row-link" href={`/shipper/cargo/${cargo.id}`}>{cargo.title}</Link>
          <small>{cargo.pickup.locality} <ArrowRight size={12} aria-label="—" /> {cargo.delivery.locality}</small></th>
        <td>{formatWindow(cargo.pickup.window, cargo.pickup.place.timeZoneId)}</td>
        <td>{formatWindow(cargo.delivery.window, cargo.delivery.place.timeZoneId)}</td>
        <td>{cargo.pieceCount} шт.<small>{formatDecimal(cargo.totalMassKg)} кг · {formatDecimal(cargo.totalVolumeM3)} м³</small></td>
        <td className="no-wrap"><strong>{formatRubles(cargo.price)}</strong></td>
        <td><StatusBadge tone={cargoStates[cargo.state].tone}>{cargoStates[cargo.state].label}</StatusBadge></td>
      </tr>)}</tbody>
    </Table>
    {(onPrevious || onNext) && <CursorPagination onPrevious={onPrevious} onNext={onNext} />}
  </Card>;
}

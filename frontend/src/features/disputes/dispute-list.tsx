"use client";

import Link from "next/link";
import { useCallback } from "react";
import { useCursorPages } from "@/api/use-resource";
import { Tabs } from "@/components/ui/interactive";
import { Button, Card, CursorPagination, EmptyState, ErrorState, Spinner, Table } from "@/components/ui/primitives";
import { loadDisputes } from "./dispute-api";
import { DisputeStatus, disputeTime } from "./dispute-details";

export function DisputeList() {
  return <Tabs label="Какие споры показать" defaultValue="open" items={[
    { value: "open", label: "Ждут решения", content: <DisputeTable open /> },
    { value: "all", label: "Все", content: <DisputeTable open={false} /> },
  ]} />;
}

function DisputeTable({ open }: { open: boolean }) {
  const { data, failure, reload, isFirst, onPrevious, onNext } = useCursorPages(
    useCallback((cursor: string | undefined, signal: AbortSignal) => loadDisputes(open, cursor, signal), [open]));
  if (failure) return <Card><ErrorState title="Споры не загрузились"><p>{failure}</p><Button onClick={reload}>Повторить</Button></ErrorState></Card>;
  if (!data) return <Card className="panel"><Spinner /></Card>;
  if (!data.items.length && isFirst) return <Card><EmptyState title={open ? "Нерешённых споров нет" : "Споров пока не было"}><p>Спор может открыть отправитель или перевозчик после погрузки.</p></EmptyState></Card>;
  return <Card className="panel">
    <Table label="Споры">
      <thead><tr><th scope="col">Спор</th><th scope="col">Кто открыл</th><th scope="col">Файлы</th><th scope="col">Статус</th></tr></thead>
      <tbody>{data.items.map(item => <tr key={item.id}>
        <th scope="row"><Link className="row-link dispute-reason" href={`/admin/disputes/${item.id}`}>{item.reason}</Link><small>{disputeTime(item.openedAt)}</small></th>
        <td>{item.openedBy === item.shipperId ? "Отправитель" : "Перевозчик"}</td>
        <td>{item.evidenceIds.length || "—"}</td>
        <td><DisputeStatus dispute={item} /></td>
      </tr>)}</tbody>
    </Table>
    {(onPrevious || onNext) && <CursorPagination onPrevious={onPrevious} onNext={onNext} />}
  </Card>;
}

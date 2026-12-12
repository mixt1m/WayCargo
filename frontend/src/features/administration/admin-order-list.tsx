"use client";

import Link from "next/link";
import { useCursorPages } from "@/api/use-resource";
import { Button, Card, CursorPagination, EmptyState, ErrorState, Spinner, StatusBadge, Table } from "@/components/ui/primitives";
import { orderStates, orderTitle } from "@/features/orders/order-model";
import { formatRubles } from "@/lib/format";
import { adminTime, loadAdminOrders } from "./administration-api";

export function AdminOrderList() {
  const { data, failure, reload, isFirst, onPrevious, onNext } = useCursorPages(loadAdminOrders);
  if (failure) return <Card><ErrorState title="Заказы не загрузились"><p>{failure}</p><Button onClick={reload}>Повторить</Button></ErrorState></Card>;
  if (!data) return <Card className="panel"><Spinner /></Card>;
  if (!data.items.length && isFirst) return <Card><EmptyState title="Заказов пока нет"><p>Заказ появится, когда отправитель примет отклик перевозчика.</p></EmptyState></Card>;
  return <Card className="panel">
    <Table label="Заказы">
      <thead><tr><th scope="col">Заказ</th><th scope="col">Цена</th><th scope="col">Статус</th><th scope="col">Изменён</th></tr></thead>
      <tbody>{data.items.map(item => {
        const { label, tone } = orderStates[item.order.state];
        return <tr key={item.order.id}>
          <th scope="row"><Link className="row-link" href={`/admin/orders/${item.order.id}`}>{orderTitle(item)}</Link>
            <small>от {adminTime(item.order.confirmedAt)}</small></th>
          <td className="no-wrap"><strong>{formatRubles(item.price)}</strong></td>
          <td><StatusBadge tone={tone}>{label}</StatusBadge>{item.hasOpenDispute && <small>открыт спор</small>}</td>
          <td>{adminTime(item.updatedAt)}</td>
        </tr>;
      })}</tbody>
    </Table>
    {(onPrevious || onNext) && <CursorPagination onPrevious={onPrevious} onNext={onNext} />}
  </Card>;
}

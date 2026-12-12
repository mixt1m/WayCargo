"use client";

import Link from "next/link";
import { Boxes, ClipboardList, PackageCheck, Send } from "lucide-react";
import { readAllPages, readApiResponse } from "@/api/client";
import { useResource } from "@/api/use-resource";
import { Table } from "@/components/ui/primitives";
import { loadForCargo } from "@/features/applications/application-api";
import { loadOrders } from "@/features/orders/order-api";
import { isOpen, orderTitle } from "@/features/orders/order-model";
import { formatRubles, formatWindow } from "@/lib/format";
import { api } from "@/session/session";
import { useSession } from "@/session/use-session";
import { Events, Greeting, Orders, Panel, ROWS, Stat, Tasks, type Task } from "./widgets";

const loadShipperOrders = async (signal: AbortSignal) => (await loadOrders("shipper", signal)).filter(isOpen);

// The API lists applications only by cargo, so the published ones are asked in small groups.
async function loadPublished(signal: AbortSignal) {
  const cargo = await readAllPages(async cursor =>
    readApiResponse(await api.GET("/api/v1/cargo/mine", { params: { query: { state: "Published", cursor, limit: 100 } }, signal })).data!);
  const items = [];
  for (let start = 0; start < cargo.length; start += 5) {
    items.push(...await Promise.all(cargo.slice(start, start + 5).map(async item =>
      ({ ...item, pending: (await loadForCargo(item.id, signal)).filter(application => application.state === "Pending").length }))));
  }
  return items.sort((a, b) => b.pending - a.pending);
}

export function ShipperOverview() {
  const session = useSession();
  const cargo = useResource(loadPublished);
  const orders = useResource(loadShipperOrders);
  const delivered = orders.data?.filter(item => item.order.state === "Delivered" && !item.hasOpenDispute) ?? [];
  const tasks: Task[] = delivered.slice(0, ROWS).map(item =>
    ({ text: `Проверьте и примите груз: ${orderTitle(item)}`, action: "Открыть заказ", href: `/shipper/orders/${item.order.id}` }));
  if (session.status === "ready" && !session.profile.phone) tasks.push({ text: "Укажите телефон для связи по заказу", action: "Добавить", href: "/shipper/profile" });

  return <>
    <Greeting />
    <Tasks items={tasks} />
    <div className="stats-grid">
      <Stat source={cargo} label="Грузы в поиске" href="/shipper/cargo" icon={<Boxes size={21} />} value={data => data.length} note={() => "Опубликованы и ждут перевозчика"} />
      <Stat source={cargo} label="Отклики без ответа" href="/shipper/applications" icon={<Send size={20} />} tone="warning"
        value={data => data.reduce((sum, item) => sum + item.pending, 0)} note={data => `Грузов с откликами: ${data.filter(item => item.pending).length}`} />
      <Stat source={orders} label="Заказы в работе" href="/shipper/orders" icon={<ClipboardList size={21} />} tone="neutral" value={data => data.length}
        note={data => `В пути: ${data.filter(item => item.order.state === "InTransit").length}`} />
      <Stat source={orders} label="Ждут приёмки" href="/shipper/orders" icon={<PackageCheck size={21} />} tone="success" value={() => delivered.length} note={() => "Доставлены, без открытых споров"} />
    </div>
    <div className="dashboard-grid">
      <Panel source={orders} title="Заказы в работе" href="/shipper/orders" linkLabel="Все заказы" empty="Заказ появится, когда вы примете отклик перевозчика." isEmpty={data => !data.length}>
        {data => <Orders items={data} workspace="shipper" />}
      </Panel>
      <Events workspace="shipper" className="two-rows" />
      <Panel source={cargo} title="Грузы в поиске" href="/shipper/applications" linkLabel="Все отклики" empty="Опубликованных грузов нет." isEmpty={data => !data.length}>
        {data => <Table label="Грузы в поиске">
          <thead><tr><th scope="col">Груз</th><th scope="col">Погрузка</th><th scope="col">Цена</th><th scope="col">Отклики</th></tr></thead>
          <tbody>{data.slice(0, ROWS).map(item => <tr key={item.id}>
            <th scope="row"><Link className="row-link" href={`/shipper/cargo/${item.id}`}>{item.title}</Link><small>{item.pickup.locality} — {item.delivery.locality}</small></th>
            <td>{formatWindow(item.pickup.window, item.pickup.place.timeZoneId)}</td>
            <td className="no-wrap"><strong>{formatRubles(item.price)}</strong></td>
            <td>{item.pending || "—"}</td>
          </tr>)}</tbody>
        </Table>}
      </Panel>
    </div>
  </>;
}
